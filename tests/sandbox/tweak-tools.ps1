<#
.SYNOPSIS
    Runs a real tweak tool (or control wait) under a JumpBag checkpoint inside Windows Sandbox.

.DESCRIPTION
    Run inside Windows Sandbox by Invoke-RoundTrips.ps1 -TweakTool. Saves installed Store apps,
    takes a default checkpoint and a wide registry checkpoint, runs one tool non-interactively
    (or sleeps for the None control run), captures defaultDiff and wideOnly, rolls back to the
    default checkpoint, and writes results\tweak-tools-<Tool>.json.
    Never run this on a real PC: it changes the machine it runs on.
#>
param(
    [Parameter(Mandatory)]
    [ValidateSet('None', 'WinUtil', 'Win11Debloat', 'Sophia')]
    [string] $Tool,
    [Parameter(Mandatory)] [string] $Exe,
    [string] $Dll,
    [Parameter(Mandatory)] [string] $Results,
    [int] $WaitSeconds = 280,
    # Run in a throwaway VM (tests\vm\Invoke-TweakToolsInVm.ps1) instead of Windows Sandbox.
    [switch] $IAmInADisposableVm
)

$ErrorActionPreference = 'Stop'
if ($env:USERNAME -ne 'WDAGUtilityAccount' -and -not $IAmInADisposableVm) {
    throw 'This test changes the PC it runs on: run it in Windows Sandbox, or in a disposable VM with -IAmInADisposableVm.'
}

# Pinned GitHub release tags for each tool run.
$ToolVersions = [ordered]@{
    None         = 'control'
    WinUtil      = '26.11.13'
    Win11Debloat = '2026.10.30'
    Sophia       = '8.1.0'
}
$TimeoutMinutes = 20

# Copy JumpBag to Program Files so elevated rollback trusts the executable location.
$program = if ($Dll) { Split-Path $Dll -Parent } else { Split-Path $Exe -Parent }
$local = Join-Path $env:ProgramFiles 'JumpBagTest\cli'
New-Item -ItemType Directory -Force -Path $local | Out-Null
Copy-Item -Path (Join-Path $program '*') -Destination $local -Recurse -Force
if ($Dll) { $Dll = Join-Path $local (Split-Path $Dll -Leaf) } else { $Exe = Join-Path $local (Split-Path $Exe -Leaf) }

$log = Join-Path $Results "tweak-tools-$Tool.log"
function Say([string] $Text) { $Text | Out-File $log -Append -Encoding utf8 }
# The test runs in a hidden window: an error that stops it goes to its log, or it's lost.
trap { if ($log) { Say "FAILED: $($_ | Out-String)" }; Write-Error $_ -ErrorAction Continue; exit 1 }

function JumpBag([string[]] $Arguments) {
    $all = if ($Dll) { @($Dll) + $Arguments } else { $Arguments }
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $Exe
    $psi.Arguments = ($all | ForEach-Object { if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ } }) -join ' '
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8
    $proc = [System.Diagnostics.Process]::Start($psi)
    # Read stderr asynchronously so large JSON diffs on stdout cannot deadlock the pipes.
    $errTask = $proc.StandardError.ReadToEndAsync()
    $stdout = $proc.StandardOutput.ReadToEnd()
    $stderr = $errTask.GetAwaiter().GetResult()
    $proc.WaitForExit()
    $combined = ($stdout, $stderr | Where-Object { $_ }) -join "`n"
    [pscustomobject]@{ Code = $proc.ExitCode; Stdout = $stdout; Stderr = $stderr; Output = $combined }
}

function Get-AppNames {
    @(Get-AppxPackage -AllUsers | Select-Object -ExpandProperty Name | Sort-Object -Unique)
}

function Test-UnderRoot([string] $KeyPath, [string[]] $Roots) {
    foreach ($root in $Roots) {
        if ($KeyPath -ieq $root -or $KeyPath.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) {
            return $true
        }
    }
    return $false
}

function Format-RegChange([object] $Change) {
    if ($Change.what -eq 'changed') { return "changed: $($Change.before) -> $($Change.after)" }
    if ($Change.what -eq 'added') {
        if ($null -ne $Change.after) { return "added: $($Change.after)" }
        return 'added'
    }
    if ($null -ne $Change.before) { return "removed (was $($Change.before))" }
    return 'removed'
}

function Invoke-TimedTool {
    param(
        [string] $FilePath,
        [string[]] $ArgumentList,
        [string] $WorkingDirectory,
        [int] $LimitMinutes
    )
    # Give stdin an empty file so any unexpected Read-Host gets EOF instead of hanging until timeout.
    $stdin = Join-Path $Results "tool-$Tool-stdin.txt"
    $stdout = Join-Path $Results "tool-$Tool-stdout.txt"
    $stderr = Join-Path $Results "tool-$Tool-stderr.txt"
    [IO.File]::WriteAllText($stdin, '')

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $proc = Start-Process -FilePath $FilePath -ArgumentList $ArgumentList -WorkingDirectory $WorkingDirectory `
        -PassThru -NoNewWindow -RedirectStandardInput $stdin -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    # Hold the OS process handle so PowerShell 5.1 preserves ExitCode after a timed WaitForExit.
    $handle = $proc.Handle
    $exited = $proc.WaitForExit($LimitMinutes * 60 * 1000)
    if ($exited) {
        $proc.Refresh()
        $exitCode = $proc.ExitCode
    }
    else {
        # Kill the process tree so child installers or dism do not linger after timeout.
        & taskkill.exe /PID $proc.Id /T /F 2>&1 | Out-Null
        $proc.WaitForExit(10000) | Out-Null
        $exitCode = 124
    }
    $sw.Stop()

    $lines = New-Object System.Collections.Generic.List[string]
    foreach ($file in $stdout, $stderr) {
        if (Test-Path $file) {
            foreach ($line in Get-Content -LiteralPath $file -ErrorAction SilentlyContinue) { $lines.Add($line) }
        }
    }
    Remove-Item $stdin -Force -ErrorAction SilentlyContinue
    [pscustomobject]@{
        TimedOut        = -not $exited
        ExitCode        = $exitCode
        DurationSeconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
        OutputLines     = @($lines)
    }
}

# 1. Record apps before, then take default and wide checkpoints.
$appsBefore = Get-AppNames
Say "== appsBefore: $($appsBefore.Count)"

$cpDefault = JumpBag @('checkpoint', 'tool-default', '--no-restore-point')
Say "== checkpoint tool-default (exit $($cpDefault.Code))`n$($cpDefault.Output)"
if ($cpDefault.Code -ne 0) { throw 'jumpbag checkpoint tool-default failed' }

$cpWide = JumpBag @('checkpoint', 'tool-wide', '--no-restore-point', '--area', 'registry', '--registry', 'HKCU', '--registry', 'HKLM\SOFTWARE', '--registry', 'HKLM\SYSTEM\CurrentControlSet')
Say "== checkpoint tool-wide (exit $($cpWide.Code))`n$($cpWide.Output)"
if ($cpWide.Code -ne 0) { throw 'jumpbag checkpoint tool-wide failed' }

# Keep downloaded tools outside %TEMP% because tools like WinUtil clear temp folders mid-run.
$toolsDir = 'C:\JumpBagTest\tools'
New-Item -ItemType Directory -Force -Path $toolsDir | Out-Null
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

$version = $ToolVersions[$Tool]
$commandText = ''
$finished = $false
$durationSeconds = 0.0
$exitCode = 0
$outputLines = @()

switch ($Tool) {
    'None' {
        $commandText = "Start-Sleep -Seconds $WaitSeconds"
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        Start-Sleep -Seconds $WaitSeconds
        $sw.Stop()
        $durationSeconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
        $finished = $true
        $outputLines = @("Control run: slept $WaitSeconds seconds with no tool run.")
    }
    'WinUtil' {
        $scriptPath = Join-Path $toolsDir 'winutil.ps1'
        $url = "https://github.com/ChrisTitusTech/winutil/releases/download/$version/winutil.ps1"
        Say "== downloading $url"
        Invoke-WebRequest -Uri $url -OutFile $scriptPath -UseBasicParsing
        # WinUtil 26.11.13 runs headless via -Preset Standard (the older -Run switch was removed).
        $argsList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $scriptPath, '-Preset', 'Standard')
        $commandText = "powershell.exe $($argsList -join ' ')"
        Say "== running: $commandText"
        $runResult = Invoke-TimedTool -FilePath 'powershell.exe' -ArgumentList $argsList -WorkingDirectory $toolsDir -LimitMinutes $TimeoutMinutes
        $durationSeconds = $runResult.DurationSeconds
        $exitCode = $runResult.ExitCode
        $outputLines = $runResult.OutputLines
        $finished = (-not $runResult.TimedOut) -and (($outputLines -join "`n") -match '=== WinUtil headless run ===')
        Copy-Item "$env:LocalAppData\winutil\logs\*.log" -Destination $Results -ErrorAction SilentlyContinue
    }
    'Win11Debloat' {
        $zipPath = Join-Path $toolsDir 'Win11Debloat.zip'
        $extractDir = Join-Path $toolsDir 'Win11Debloat'
        $url = "https://github.com/Raphire/Win11Debloat/releases/download/$version/Win11Debloat.zip"
        Say "== downloading $url"
        Invoke-WebRequest -Uri $url -OutFile $zipPath -UseBasicParsing
        Expand-Archive -LiteralPath $zipPath -DestinationPath $extractDir -Force
        $mainScript = Get-ChildItem -LiteralPath $extractDir -Filter 'Win11Debloat.ps1' -Recurse | Select-Object -First 1
        if (-not $mainScript) { throw 'Win11Debloat.ps1 not found in archive' }
        $argsList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $mainScript.FullName, '-RunDefaults', '-Silent')
        $commandText = "powershell.exe $($argsList -join ' ')"
        Say "== running: $commandText"
        $runResult = Invoke-TimedTool -FilePath 'powershell.exe' -ArgumentList $argsList -WorkingDirectory $mainScript.DirectoryName -LimitMinutes $TimeoutMinutes
        $durationSeconds = $runResult.DurationSeconds
        $exitCode = $runResult.ExitCode
        $outputLines = $runResult.OutputLines
        $finished = (-not $runResult.TimedOut) -and ($exitCode -eq 0)
        Copy-Item "$env:LocalAppData\Win11Debloat\Logs\*.log" -Destination $Results -ErrorAction SilentlyContinue
    }
    'Sophia' {
        $zipPath = Join-Path $toolsDir 'Sophia.zip'
        $extractDir = Join-Path $toolsDir 'Sophia'
        $url = "https://github.com/farag2/Sophia-Script-for-Windows/releases/download/$version/Sophia.Script.for.Windows.11.v$version.zip"
        Say "== downloading $url"
        Invoke-WebRequest -Uri $url -OutFile $zipPath -UseBasicParsing
        Expand-Archive -LiteralPath $zipPath -DestinationPath $extractDir -Force
        $tabScript = Get-ChildItem -LiteralPath $extractDir -Filter 'Import-TabCompletion.ps1' -Recurse | Select-Object -First 1
        $presetScript = Get-ChildItem -LiteralPath $extractDir -Filter 'Sophia.ps1' -Recurse | Select-Object -First 1
        if (-not $tabScript -or -not $presetScript) { throw 'Sophia scripts not found in archive' }

        # Sophia reads its minimum Windows build from a live list on its main branch, so a test image that isn't
        # fully updated is refused (before refusing, it turns on Microsoft Update and starts update scans). Point
        # that one lookup at a name that can't resolve: Sophia then uses the minimum built into this release.
        # Nothing else in the tool changes.
        $initialActions = Get-ChildItem -LiteralPath $extractDir -Filter 'InitialActions.ps1' -Recurse | Select-Object -First 1
        $buildList = 'https://raw.githubusercontent.com/farag2/Sophia-Script-for-Windows/main/Windows_Builds.json'
        $source = [IO.File]::ReadAllText($initialActions.FullName)
        if (-not $source.Contains($buildList)) { throw "Sophia's build check changed: $($initialActions.FullName) doesn't read $buildList." }
        [IO.File]::WriteAllText($initialActions.FullName, $source.Replace($buildList, 'https://sophia-build-list.invalid/Windows_Builds.json'), (New-Object System.Text.UTF8Encoding($true)))
        Say "== Sophia's live minimum-build lookup points at an unreachable name, so it uses the release's own minimum"

        # Extract Sophia.ps1 uncommented preset calls, omitting functions that open dialogs or interactive menus.
        $prompting = @('ScheduledTasks', 'WindowsFeatures', 'WindowsCapabilities', 'Set-UserShellFolderLocation', 'Import-Associations', 'Install-WSL', 'Uninstall-UWPApps')
        $funcs = New-Object System.Collections.Generic.List[string]
        $inBlockComment = $false
        foreach ($rawLine in Get-Content -LiteralPath $presetScript.FullName -Encoding UTF8) {
            $line = $rawLine.Trim()
            if ($line.StartsWith('<#')) { $inBlockComment = $true; continue }
            if ($inBlockComment) {
                if ($line.EndsWith('#>') -or $line -eq '#>') { $inBlockComment = $false }
                continue
            }
            if (-not $line -or $line.StartsWith('#')) { continue }
            if ($line -match '^(\.|if\s*\(|\{|\}|exit\b|InitialActions\b|PostActions\b)') { continue }
            $fnName = ($line -split '\s+')[0]
            if ($prompting -contains $fnName) { continue }
            $funcs.Add($line)
        }

        $quotedFuncs = ($funcs | ForEach-Object { "'" + $_.Replace("'", "''") + "'" }) -join ', '
        $runnerPath = Join-Path $toolsDir 'run-sophia.ps1'
        $runnerBody = @"
Set-Location '$($tabScript.DirectoryName.Replace("'", "''"))'
. .\Import-TabCompletion.ps1
if (`$Global:Failed) { exit 1 }
Sophia -Functions @($quotedFuncs)
Write-Output '__SOPHIA_FINISHED__'
"@
        [IO.File]::WriteAllText($runnerPath, $runnerBody, (New-Object System.Text.UTF8Encoding($false)))
        $argsList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $runnerPath)
        $commandText = "(live minimum-build lookup disabled) . .\Import-TabCompletion.ps1; Sophia -Functions @($quotedFuncs)"
        Say "== running ($($funcs.Count) functions): powershell.exe $($argsList -join ' ')"
        $runResult = Invoke-TimedTool -FilePath 'powershell.exe' -ArgumentList $argsList -WorkingDirectory $tabScript.DirectoryName -LimitMinutes $TimeoutMinutes
        $durationSeconds = $runResult.DurationSeconds
        $exitCode = $runResult.ExitCode
        $outputLines = $runResult.OutputLines
        # InitialActions calls plain exit on preflight failure, so check for the completion marker.
        $finished = (-not $runResult.TimedOut) -and (($outputLines -join "`n") -match '__SOPHIA_FINISHED__')
    }
}

Say "== tool finished=$finished exit=$exitCode duration=${durationSeconds}s"
if ($outputLines.Count -gt 0) { Say ($outputLines -join "`n") }

# 2. Capture defaultDiff and wideOnly (keys outside DefaultRoots).
$diffDefault = JumpBag @('diff', 'tool-default', '--json')
if ($diffDefault.Code -ne 0) { throw "jumpbag diff tool-default failed: $($diffDefault.Output)" }
$defaultJson = $diffDefault.Stdout | ConvertFrom-Json
$defaultRoots = @($defaultJson.checkpoint.registryRoots)
if ($defaultRoots.Count -eq 0) { throw 'defaultDiff checkpoint returned no registryRoots' }
$defaultChanges = @($defaultJson.changes)

$diffWide = JumpBag @('diff', 'tool-wide', '--area', 'registry', '--json')
if ($diffWide.Code -ne 0) { throw "jumpbag diff tool-wide failed: $($diffWide.Output)" }
$wideJson = $diffWide.Stdout | ConvertFrom-Json
$wideOnly = @(
    foreach ($c in @($wideJson.changes)) {
        if (-not (Test-UnderRoot -KeyPath $c.item -Roots $defaultRoots)) {
            [ordered]@{
                key    = $c.item
                change = Format-RegChange $c
            }
        }
    }
)

# Log any wide registry keys placed under other areas (e.g. policies) that still fell outside DefaultRoots.
$diffWideAll = JumpBag @('diff', 'tool-wide', '--json')
if ($diffWideAll.Code -eq 0) {
    $wideAllJson = $diffWideAll.Stdout | ConvertFrom-Json
    $otherOutside = @($wideAllJson.changes | Where-Object { $_.area -ne 'registry' -and $_.item -match '^HK(CU|LM)\\' -and -not (Test-UnderRoot -KeyPath $_.item -Roots $defaultRoots) })
    Say "== wide non-registry-area keys outside defaultRoots: $($otherOutside.Count)"
    foreach ($o in $otherOutside) { Say "   [$($o.area)] $($o.what) $($o.item)" }
}

# 3. Record apps after tool, roll back to tool-default, diff again, and record apps after rollback.
$appsAfterTool = Get-AppNames

$rollback = JumpBag @('rollback', 'tool-default', '--yes')
Say "== rollback (exit $($rollback.Code))`n$($rollback.Output)"

$diffAfter = JumpBag @('diff', 'tool-default', '--json')
if ($diffAfter.Code -ne 0) { throw "jumpbag diff after rollback failed: $($diffAfter.Output)" }
$afterJson = $diffAfter.Stdout | ConvertFrom-Json

$leftByArea = [ordered]@{}
foreach ($group in (@($afterJson.changes) | Group-Object -Property area)) {
    $items = @(
        foreach ($c in $group.Group) {
            $line = "$($c.what) $($c.item)"
            if ($null -ne $c.before -or $null -ne $c.after) { $line += " ($($c.before) -> $($c.after))" }
            if ($c.cantPutBack) { $line += " [cantPutBack: $($c.cantPutBack)]" }
            $line
        }
    )
    $leftByArea[$group.Name] = $items
}

$appsAfterRollback = Get-AppNames
$outputTail = if ($outputLines.Count -gt 0) { ($outputLines | Select-Object -Last 80) -join "`n" } else { '' }

$report = [ordered]@{
    tool              = $Tool
    toolVersion       = $version
    command           = $commandText
    durationSeconds   = $durationSeconds
    exitCode          = $exitCode
    finished          = $finished
    toolOutputTail    = $outputTail
    defaultDiff       = @($defaultChanges)
    wideOnly          = @($wideOnly)
    leftAfterRollback = $leftByArea
    appsBefore        = @($appsBefore)
    appsAfterTool     = @($appsAfterTool)
    appsAfterRollback = @($appsAfterRollback)
}

$outPath = Join-Path $Results "tweak-tools-$Tool.json"
[IO.File]::WriteAllText($outPath, ($report | ConvertTo-Json -Depth 8), (New-Object System.Text.UTF8Encoding($false)))
Say "== wrote $outPath (defaultDiff=$($defaultChanges.Count), wideOnly=$($wideOnly.Count), rollbackExit=$($rollback.Code))"
exit 0
