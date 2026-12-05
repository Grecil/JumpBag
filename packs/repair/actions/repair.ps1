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

function ScanSystemFiles {
    $null = sfc.exe /scannow
    return @{ exitCode = $LASTEXITCODE }
}

function Test-RecentUnrepairable {
    param([string[]] $Lines, [datetime] $Since)

    foreach ($line in $Lines) {
        if ($line.Length -lt 19) { continue }
        $stamp = [datetime]::MinValue
        if ([datetime]::TryParseExact($line.Substring(0, 19), 'yyyy-MM-dd HH:mm:ss', [cultureinfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::AssumeLocal, [ref] $stamp) -and $stamp -ge $Since) {
            return $true
        }
    }
    return $false
}

function Select-LastScan {
    param([string[]] $Lines)

    # shortcut: SFC logs this line per ~100-component batch, so a repair spanning more than one batch could hide earlier 'Cannot repair' lines; switch to a scan-start boundary if that shows up.
    $start = 0
    for ($i = 0; $i -lt $Lines.Count; $i++) {
        if ($Lines[$i] -match '\[SR\] Beginning Verify and Repair transaction') { $start = $i + 1 }
    }
    if ($start -ge $Lines.Count) { return @() }
    return $Lines[$start..($Lines.Count - 1)]
}

function TestSystemFilesRepaired {
    # SFC writes "[SR] Cannot repair member file" to the CBS log (always in English) for files it couldn't fix.
    # Only the latest scan counts: SFC run again after DISM would otherwise fail on the first run's lines.
    $log = Join-Path $env:windir 'Logs\CBS\CBS.log'
    $lines = @(Select-String -LiteralPath $log -Pattern '\[SR\] Beginning Verify and Repair transaction', '\[SR\] Cannot repair member file' -ErrorAction SilentlyContinue | ForEach-Object { $_.Line })
    $unrepairable = @(Select-LastScan -Lines $lines | Where-Object { $_ -match '\[SR\] Cannot repair member file' })
    if (Test-RecentUnrepairable -Lines $unrepairable -Since (Get-Date).AddHours(-3)) {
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
