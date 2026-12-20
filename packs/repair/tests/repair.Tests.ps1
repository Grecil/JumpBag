# Pester 5 tests for the repair pack's log reading. Running SFC, DISM and the cache reset is left to
# the repair test in Windows Sandbox (tests/vm/repair.ps1).

BeforeAll {
    . "$PSScriptRoot/../actions/repair.ps1"
}

Describe 'CBS log' {
    It 'finds unrepairable files reported since a time' {
        $lines = @('2026-11-23 10:00:00, Info  CSI  00000009 [SR] Cannot repair member file [l:20]''shell32.dll''')
        @(Select-ScanUnrepairable -Lines $lines -ScanStart ([datetime] '2026-11-23 09:00')) | Should -Be @($lines[0])
        @(Select-ScanUnrepairable -Lines $lines -ScanStart ([datetime] '2026-11-23 11:00')) | Should -BeNullOrEmpty
    }

    It 'ignores lines without a timestamp' {
        @(Select-ScanUnrepairable -Lines @('[SR] Cannot repair member file') -ScanStart ([datetime] '2000-01-01')) | Should -BeNullOrEmpty
    }

    It 'ignores unrepairable files from an earlier scan' {
        $lines = @(
            '2026-11-23 10:00:00, Info  CSI  00000009 [SR] Cannot repair member file [l:20]''shell32.dll'''
            '2026-11-23 10:40:00, Info  CSI  0000000a [SR] Beginning Verify and Repair transaction'
            '2026-11-23 10:50:00, Info  CSI  0000000b [SR] Verify complete'
        )
        $latest = @(Select-LastScan -Lines $lines)
        $latest | Should -Be @($lines[2])
        @(Select-ScanUnrepairable -Lines $lines -Now ([datetime] '2026-11-23 11:00')) | Should -BeNullOrEmpty
    }

    It 'keeps the latest scan''s unrepairable files' {
        $lines = @(
            '2026-11-23 10:40:00, Info  CSI  0000000a [SR] Beginning Verify and Repair transaction'
            '2026-11-23 10:00:00, Info  CSI  00000009 [SR] Cannot repair member file [l:20]''shell32.dll'''
            '2026-11-23 10:50:00, Info  CSI  0000000b [SR] Verify complete'
        )
        $latest = @(Select-LastScan -Lines $lines)
        $latest | Should -Contain $lines[1]
        @(Select-ScanUnrepairable -Lines $lines -Now ([datetime] '2026-11-23 11:00')) | Should -Be @($lines[1])
    }

    It 'finds an unrepairable file in an earlier batch of the same scan when a start time is set' {
        $lines = @(
            '2026-11-23 10:40:00, Info  CSI  0000000a [SR] Beginning Verify and Repair transaction'
            '2026-11-23 10:41:00, Info  CSI  0000000b [SR] Cannot repair member file [l:20]''shell32.dll'''
            '2026-11-23 10:45:00, Info  CSI  0000000c [SR] Beginning Verify and Repair transaction'
            '2026-11-23 10:50:00, Info  CSI  0000000d [SR] Verify complete'
        )
        $found = @(Select-ScanUnrepairable -Lines $lines -ScanStart ([datetime] '2026-11-23 10:40:00'))
        $found | Should -Be @($lines[1])
    }

    It 'ignores unrepairable files stamped before the scan start time' {
        $lines = @(
            '2026-11-23 10:00:00, Info  CSI  00000009 [SR] Cannot repair member file [l:20]''old.dll'''
            '2026-11-23 10:40:00, Info  CSI  0000000a [SR] Beginning Verify and Repair transaction'
            '2026-11-23 10:45:00, Info  CSI  0000000b [SR] Beginning Verify and Repair transaction'
            '2026-11-23 10:50:00, Info  CSI  0000000c [SR] Verify complete'
        )
        $found = @(Select-ScanUnrepairable -Lines $lines -ScanStart ([datetime] '2026-11-23 10:40:00'))
        $found | Should -BeNullOrEmpty
    }

    It 'counts an unrepairable file stamped in the exact starting second' {
        $lines = @(
            '2026-11-23 10:40:00, Info  CSI  0000000a [SR] Beginning Verify and Repair transaction'
            '2026-11-23 10:40:00, Info  CSI  0000000b [SR] Cannot repair member file [l:20]''same-second.dll'''
        )
        $found = @(Select-ScanUnrepairable -Lines $lines -ScanStart ([datetime] '2026-11-23 10:40:00'))
        $found | Should -Be @($lines[1])
    }

    It 'falls back to the last batch and 3-hour window when no scan start time is set' {
        $lines = @(
            '2026-11-23 06:00:00, Info  CSI  00000008 [SR] Cannot repair member file [l:20]''stale.dll'''
            '2026-11-23 10:30:00, Info  CSI  00000009 [SR] Beginning Verify and Repair transaction'
            '2026-11-23 10:35:00, Info  CSI  0000000a [SR] Cannot repair member file [l:20]''batch1.dll'''
            '2026-11-23 10:40:00, Info  CSI  0000000b [SR] Beginning Verify and Repair transaction'
            '2026-11-23 10:42:00, Info  CSI  0000000c [SR] Cannot repair member file [l:20]''batch2.dll'''
        )
        $found = @(Select-ScanUnrepairable -Lines $lines -Now ([datetime] '2026-11-23 11:00:00'))
        $found | Should -Be @($lines[4])

        $staleOnly = @(
            '2026-11-23 06:00:00, Info  CSI  0000000d [SR] Beginning Verify and Repair transaction'
            '2026-11-23 06:05:00, Info  CSI  0000000e [SR] Cannot repair member file [l:20]''stale.dll'''
        )
        @(Select-ScanUnrepairable -Lines $staleOnly -Now ([datetime] '2026-11-23 11:00:00')) | Should -BeNullOrEmpty
    }
}

Describe 'SFC exit and log verification' {
    BeforeEach {
        $script:SfcScanStart = $null
        $script:SfcExitCode = $null
    }

    It 'fails when sfc.exe exits non-zero' {
        function sfc.exe { $global:LASTEXITCODE = 1 }
        Mock Test-ScanRecorded { $true }
        Mock Select-ScanUnrepairable { @() }
        ScanSystemFiles | Out-Null
        { TestSystemFilesRepaired } | Should -Throw '*before it finished (exit code 1)*'
    }

    It 'fails verify when CBS.log has no scan entry since SFC started' {
        $windir = Join-Path $TestDrive 'Windows'
        $logDir = Join-Path $windir 'Logs\CBS'
        New-Item -ItemType Directory -Path $logDir -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $logDir 'CBS.log') -Value '2020-01-01 00:00:00, Info  CSI  00000001 [SR] Verify complete'
        $savedWindir = $env:windir
        $env:windir = $windir
        try {
            $script:SfcScanStart = [datetime] '2026-12-20 10:00:00'
            { TestSystemFilesRepaired } | Should -Throw '*CBS.log*'
        }
        finally {
            $env:windir = $savedWindir
        }
    }

    It 'passes verify when CBS.log records a scan since SFC started with no unrepairable files' {
        $windir = Join-Path $TestDrive 'WindowsOk'
        $logDir = Join-Path $windir 'Logs\CBS'
        New-Item -ItemType Directory -Path $logDir -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $logDir 'CBS.log') -Value @(
            '2026-12-20 10:00:01, Info  CSI  00000001 [SR] Beginning Verify and Repair transaction'
            '2026-12-20 10:00:05, Info  CSI  00000002 [SR] Verify complete'
        )
        $savedWindir = $env:windir
        $env:windir = $windir
        try {
            $script:SfcScanStart = [datetime] '2026-12-20 10:00:00'
            TestSystemFilesRepaired | Should -BeTrue
        }
        finally {
            $env:windir = $savedWindir
        }
    }
}

Describe 'Windows Update cache reset and restore' {
    BeforeEach {
        $script:started = @()
        $script:stopped = @()
        $script:running = @('wuauserv', 'bits', 'usosvc')
        Mock Get-CachePaths {
            @{
                Cache = (Join-Path $TestDrive 'SoftwareDistribution')
                Backup = (Join-Path $TestDrive 'SoftwareDistribution.agent-backup')
            }
        }
        Mock Get-Service {
            param($Name)
            $status = if ($script:running -contains $Name) { 'Running' } else { 'Stopped' }
            [pscustomobject] @{ Name = $Name; Status = $status }
        }
        Mock Stop-Service { param($Name) $script:stopped += $Name }
        Mock Start-Service { param($Name) $script:started += $Name }
    }

    It 'starts every service that was running again after a successful reset' {
        Mock Rename-Item { }
        ResetUpdateCache
        $script:started | Should -Contain 'wuauserv'
        $script:started | Should -Contain 'bits'
        $script:started | Should -Contain 'usosvc'
    }

    It 'starts every service that was running again when renaming fails' {
        Mock Rename-Item { throw 'file in use' }
        { ResetUpdateCache } | Should -Throw '*file in use*'
        $script:started | Should -Contain 'wuauserv'
        $script:started | Should -Contain 'bits'
        $script:started | Should -Contain 'usosvc'
    }

    It 'does not fail or touch services on restore when nothing changed' {
        $paths = Get-CachePaths
        New-Item -ItemType Directory -Path $paths.Cache -Force | Out-Null
        Remove-Item -LiteralPath $paths.Backup -Recurse -Force -ErrorAction SilentlyContinue
        { RestoreUpdateCache -Captured @{ cache = $true; backup = $false } } | Should -Not -Throw
        $script:stopped | Should -BeNullOrEmpty
        $script:started | Should -BeNullOrEmpty
    }

    It 'throws on restore when backup is missing and cache is not as captured' {
        $paths = Get-CachePaths
        Remove-Item -LiteralPath $paths.Cache -Recurse -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $paths.Backup -Recurse -Force -ErrorAction SilentlyContinue
        { RestoreUpdateCache -Captured @{ cache = $true; backup = $false } } | Should -Throw '*backup*gone*'
    }

    It 'starts every service that was running again when restore renaming fails' {
        $paths = Get-CachePaths
        New-Item -ItemType Directory -Path $paths.Backup -Force | Out-Null
        Mock Rename-Item { throw 'access denied' }
        { RestoreUpdateCache -Captured @{ cache = $true; backup = $false } } | Should -Throw '*access denied*'
        $script:started | Should -Contain 'wuauserv'
        $script:started | Should -Contain 'bits'
        $script:started | Should -Contain 'usosvc'
    }
}
