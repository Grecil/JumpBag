# Pester 5 tests for the theme pack. The engine tests apply and undo themes; this only checks the
# script hands the pack's themes folder to the engine.

BeforeAll {
    $PackFolder = 'C:\packs\theme'
    . "$PSScriptRoot/../actions/theme.ps1"
}

Describe 'Built-in themes' {
    It 'are looked up in the pack''s themes folder' {
        Get-BuiltInThemes | Should -Be 'C:\packs\theme\themes'
    }
}
