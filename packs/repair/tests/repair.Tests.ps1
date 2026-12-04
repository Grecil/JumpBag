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
}
