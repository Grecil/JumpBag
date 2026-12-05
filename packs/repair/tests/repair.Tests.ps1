# Pester 5 tests for the repair pack's log reading. Running SFC, DISM and the cache reset is left to
# the repair test in Windows Sandbox (tests/vm/repair.ps1).

BeforeAll {
    . "$PSScriptRoot/../actions/repair.ps1"
}

Describe 'CBS log' {
    It 'finds unrepairable files reported since a time' {
        $lines = @('2026-11-23 10:00:00, Info  CSI  00000009 [SR] Cannot repair member file [l:20]''shell32.dll''')
        Test-RecentUnrepairable -Lines $lines -Since ([datetime] '2026-11-23 09:00') | Should -BeTrue
        Test-RecentUnrepairable -Lines $lines -Since ([datetime] '2026-11-23 11:00') | Should -BeFalse
    }

    It 'ignores lines without a timestamp' {
        Test-RecentUnrepairable -Lines @('[SR] Cannot repair member file') -Since ([datetime] '2000-01-01') | Should -BeFalse
    }

    It 'ignores unrepairable files from an earlier scan' {
        $lines = @(
            '2026-11-23 10:00:00, Info  CSI  00000009 [SR] Cannot repair member file [l:20]''shell32.dll'''
            '2026-11-23 10:40:00, Info  CSI  0000000a [SR] Beginning Verify and Repair transaction'
            '2026-11-23 10:50:00, Info  CSI  0000000b [SR] Verify complete'
        )
        $latest = @(Select-LastScan -Lines $lines)
        $latest | Should -Be @($lines[2])
        $unrepairable = @($latest | Where-Object { $_ -match '\[SR\] Cannot repair member file' })
        Test-RecentUnrepairable -Lines $unrepairable -Since ([datetime] '2026-11-23 09:00') | Should -BeFalse
    }

    It 'keeps the latest scan''s unrepairable files' {
        $lines = @(
            '2026-11-23 10:40:00, Info  CSI  0000000a [SR] Beginning Verify and Repair transaction'
            '2026-11-23 10:00:00, Info  CSI  00000009 [SR] Cannot repair member file [l:20]''shell32.dll'''
            '2026-11-23 10:50:00, Info  CSI  0000000b [SR] Verify complete'
        )
        $latest = @(Select-LastScan -Lines $lines)
        $latest | Should -Contain $lines[1]
        $unrepairable = @($latest | Where-Object { $_ -match '\[SR\] Cannot repair member file' })
        Test-RecentUnrepairable -Lines $unrepairable -Since ([datetime] '2026-11-23 09:00') | Should -BeTrue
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
