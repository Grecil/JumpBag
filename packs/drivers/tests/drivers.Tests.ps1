# Pester 5 tests for the drivers pack's pure helpers. Rollbacks on real devices are tested on
# hardware with the owner's consent (docs/repair-and-drivers.md).

BeforeAll {
    . "$PSScriptRoot/../actions/drivers.ps1"
}

Describe 'backup folder names' {
    It 'keeps device names readable and safe as folder names' {
        ConvertTo-SafeName -Name 'Intel(R) Wi-Fi 6 AX201 160MHz' | Should -Be 'Intel_R_ Wi-Fi 6 AX201 160MHz'
        ConvertTo-SafeName -Name 'a\b/c:d' | Should -Be 'a_b_c_d'
    }
}
