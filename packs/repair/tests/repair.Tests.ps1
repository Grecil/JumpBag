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
}
