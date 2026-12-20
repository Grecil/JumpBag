# Repair: DISM, SFC and the Windows Update download cache.
# dism.exe and sfc.exe print in the display language, so only their exit codes are read.
# The cache reset renames SoftwareDistribution and never touches System32 (catroot2): changing
# Windows' own files is a hazard this action doesn't need.

function RestoreHealth {
    $output = @(dism.exe /Online /Cleanup-Image /RestoreHealth /NoRestart)
    $code = $LASTEXITCODE
    # 0: done; 3010: done, a restart finishes it.
    if ($code -ne 0 -and $code -ne 3010) {
        $last = @($output | Where-Object { "$_".Trim() } | Select-Object -Last 2)
        throw "DISM RestoreHealth failed (exit code $code): $($last -join ' '). It needs the internet; without it, give DISM a Windows image as the source."
    }
    return @{ exitCode = $code; restartNeeded = ($code -eq 3010) }
}

$script:SfcScanStart = $null
$script:SfcExitCode = $null

function ScanSystemFiles {
    # Truncate to whole seconds: CBS.log stamps have no fractions, so a failure in the start second would otherwise sort before it.
    $now = Get-Date
    $script:SfcScanStart = [datetime]::new($now.Year, $now.Month, $now.Day, $now.Hour, $now.Minute, $now.Second, $now.Kind)
    $script:SfcExitCode = $null
    $null = sfc.exe /scannow
    $script:SfcExitCode = $LASTEXITCODE
    return @{ exitCode = $LASTEXITCODE }
}

function Select-LastScan {
    param([string[]] $Lines)

    # Fallback only (when verify runs outside the scan's transaction): SFC logs this line per ~100-component batch, so this covers only the last batch.
    $start = 0
    for ($i = 0; $i -lt $Lines.Count; $i++) {
        if ($Lines[$i] -match '\[SR\] Beginning Verify and Repair transaction') { $start = $i + 1 }
    }
    if ($start -ge $Lines.Count) { return @() }
    return $Lines[$start..($Lines.Count - 1)]
}

function Test-ScanRecorded {
    param([string[]] $Lines, [datetime] $ScanStart)

    foreach ($line in $Lines) {
        if ($line -notmatch '\[SR\] (Beginning Verify and Repair transaction|Verify complete)' -or $line.Length -lt 19) { continue }
        $stamp = [datetime]::MinValue
        if ([datetime]::TryParseExact($line.Substring(0, 19), 'yyyy-MM-dd HH:mm:ss', [cultureinfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::AssumeLocal, [ref] $stamp) -and $stamp -ge $ScanStart) {
            return $true
        }
    }
    return $false
}

function Select-ScanUnrepairable {
    param([string[]] $Lines, [Nullable[datetime]] $ScanStart = $null, [datetime] $Now = (Get-Date))

    # With the scan's start time every batch of this scan counts; without it, the last batch within 3 hours.
    $since = if ($null -ne $ScanStart) { $ScanStart } else { $Now.AddHours(-3) }
    $candidates = if ($null -ne $ScanStart) { $Lines } else { @(Select-LastScan -Lines $Lines) }
    foreach ($line in $candidates) {
        if ($line -notmatch '\[SR\] Cannot repair member file' -or $line.Length -lt 19) { continue }
        $stamp = [datetime]::MinValue
        if ([datetime]::TryParseExact($line.Substring(0, 19), 'yyyy-MM-dd HH:mm:ss', [cultureinfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::AssumeLocal, [ref] $stamp) -and $stamp -ge $since) {
            $line
        }
    }
}

function TestSystemFilesRepaired {
    # SFC writes "[SR] Cannot repair member file" to the CBS log (always in English) for files it couldn't fix.
    # Only the latest scan counts: SFC run again after DISM would otherwise fail on the first run's lines.
    $log = Join-Path $env:windir 'Logs\CBS\CBS.log'
    $lines = @(Select-String -LiteralPath $log -Pattern '\[SR\] Beginning Verify and Repair transaction', '\[SR\] Verify complete', '\[SR\] Cannot repair member file' -ErrorAction SilentlyContinue | ForEach-Object { $_.Line })
    if ($null -ne $script:SfcScanStart -and -not (Test-ScanRecorded -Lines $lines -ScanStart $script:SfcScanStart)) {
        throw "SFC didn't scan (exit code $($script:SfcExitCode)): CBS.log has no scan since it started. Restart the PC if a repair or update is waiting, then run repair.sfc again."
    }
    if (@(Select-ScanUnrepairable -Lines $lines -ScanStart $script:SfcScanStart).Count -gt 0) {
        throw 'SFC found system files it could not repair. Run repair.dism-restorehealth first, then SFC again.'
    }
    if ($script:SfcExitCode) {
        throw "SFC stopped before it finished (exit code $($script:SfcExitCode)). Restart the PC if a repair or update is waiting, then run repair.sfc again."
    }
    return $true
}

function Get-CachePaths {
    $windows = $env:windir
    return @{
        Cache = Join-Path $windows 'SoftwareDistribution'
        Backup = Join-Path $windows 'SoftwareDistribution.agent-backup'
    }
}

function CanResetUpdateCache {
    $paths = Get-CachePaths
    if (Test-Path -LiteralPath $paths.Backup) {
        throw "A backup from an earlier reset still exists ($($paths.Backup)). Undo that reset, or delete the backup, first."
    }
    return $true
}

function GetUpdateCacheState {
    $paths = Get-CachePaths
    return @{ cache = (Test-Path -LiteralPath $paths.Cache); backup = (Test-Path -LiteralPath $paths.Backup) }
}

function Invoke-WithUpdateServicesStopped {
    param([scriptblock] $Script, [string[]] $AlsoStartOnSuccess = @())

    $names = @('wuauserv', 'bits', 'usosvc')
    $wasRunning = @($names | Where-Object {
        $service = Get-Service -Name $_ -ErrorAction SilentlyContinue
        $service -and "$($service.Status)" -eq 'Running'
    })
    $succeeded = $false
    try {
        Stop-Service -Name $names -Force -ErrorAction SilentlyContinue
        & $Script
        $succeeded = $true
    }
    finally {
        $toStart = if ($succeeded) { @($wasRunning + $AlsoStartOnSuccess | Select-Object -Unique) } else { $wasRunning }
        # Start one at a time so one failure never leaves the other services stopped.
        foreach ($name in $toStart) {
            Start-Service -Name $name -ErrorAction SilentlyContinue
        }
    }
}

function ResetUpdateCache {
    $paths = Get-CachePaths
    Invoke-WithUpdateServicesStopped -AlsoStartOnSuccess @('bits', 'wuauserv') -Script {
        Rename-Item -LiteralPath $paths.Cache -NewName 'SoftwareDistribution.agent-backup'
    }
}

function TestUpdateCacheReset {
    $paths = Get-CachePaths
    # Windows Update recreates an empty cache folder when it starts.
    for ($i = 0; $i -lt 30 -and -not (Test-Path -LiteralPath $paths.Cache); $i++) { Start-Sleep -Seconds 1 }
    return (Test-Path -LiteralPath $paths.Backup) -and (Test-Path -LiteralPath $paths.Cache)
}

function RestoreUpdateCache {
    param([hashtable] $Captured)

    $paths = Get-CachePaths
    $cacheExists = Test-Path -LiteralPath $paths.Cache
    $backupExists = Test-Path -LiteralPath $paths.Backup
    if ($cacheExists -eq [bool]$Captured.cache -and $backupExists -eq [bool]$Captured.backup) { return }
    if (-not $backupExists) { throw "The backup ($($paths.Backup)) is gone, so the old cache can't be put back." }
    Invoke-WithUpdateServicesStopped -Script {
        if (Test-Path -LiteralPath $paths.Cache) { Remove-Item -LiteralPath $paths.Cache -Recurse -Force }
        Rename-Item -LiteralPath $paths.Backup -NewName 'SoftwareDistribution'
    }
}
