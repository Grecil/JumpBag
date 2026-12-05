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

function ScanSystemFiles {
    # Truncate to whole seconds: CBS.log stamps have no fractions, so a failure in the start second would otherwise sort before it.
    $now = Get-Date
    $script:SfcScanStart = [datetime]::new($now.Year, $now.Month, $now.Day, $now.Hour, $now.Minute, $now.Second, $now.Kind)
    $null = sfc.exe /scannow
    return @{ exitCode = $LASTEXITCODE }
}

function Get-CbsTimestamp {
    param([string] $Line)

    if ($Line.Length -lt 19) { return $null }
    $stamp = [datetime]::MinValue
    if ([datetime]::TryParseExact($Line.Substring(0, 19), 'yyyy-MM-dd HH:mm:ss', [cultureinfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::AssumeLocal, [ref] $stamp)) {
        return $stamp
    }
    return $null
}

function Test-RecentUnrepairable {
    param([string[]] $Lines, [datetime] $Since)

    foreach ($line in $Lines) {
        $stamp = Get-CbsTimestamp -Line $line
        if ($null -ne $stamp -and $stamp -ge $Since) {
            return $true
        }
    }
    return $false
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

function Select-ScanUnrepairable {
    param([string[]] $Lines, [Nullable[datetime]] $ScanStart = $null, [datetime] $Now = (Get-Date))

    $since = if ($null -ne $ScanStart) { $ScanStart } else { $Now.AddHours(-3) }
    $candidates = if ($null -ne $ScanStart) { $Lines } else { @(Select-LastScan -Lines $Lines) }
    $found = @()
    foreach ($line in $candidates) {
        if ($line -notmatch '\[SR\] Cannot repair member file') { continue }
        $stamp = Get-CbsTimestamp -Line $line
        if ($null -ne $stamp -and $stamp -ge $since) {
            $found += $line
        }
    }
    return $found
}

function TestSystemFilesRepaired {
    # SFC writes "[SR] Cannot repair member file" to the CBS log (always in English) for files it couldn't fix.
    # Only the latest scan counts: SFC run again after DISM would otherwise fail on the first run's lines.
    $log = Join-Path $env:windir 'Logs\CBS\CBS.log'
    $lines = @(Select-String -LiteralPath $log -Pattern '\[SR\] Beginning Verify and Repair transaction', '\[SR\] Cannot repair member file' -ErrorAction SilentlyContinue | ForEach-Object { $_.Line })
    if (@(Select-ScanUnrepairable -Lines $lines -ScanStart $script:SfcScanStart).Count -gt 0) {
        throw 'SFC found system files it could not repair. Run repair.dism-restorehealth first, then SFC again.'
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

function ResetUpdateCache {
    $paths = Get-CachePaths
    Stop-Service -Name wuauserv, bits, usosvc -Force -ErrorAction SilentlyContinue
    Rename-Item -LiteralPath $paths.Cache -NewName 'SoftwareDistribution.agent-backup'
    Start-Service -Name bits, wuauserv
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
    if (-not (Test-Path -LiteralPath $paths.Backup)) { throw "The backup ($($paths.Backup)) is gone, so the old cache can't be put back." }
    Stop-Service -Name wuauserv, bits, usosvc -Force -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $paths.Cache) { Remove-Item -LiteralPath $paths.Cache -Recurse -Force }
    Rename-Item -LiteralPath $paths.Backup -NewName 'SoftwareDistribution'
    Start-Service -Name bits, wuauserv
}
