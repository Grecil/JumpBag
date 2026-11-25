# Pester 5 tests for the permissions pack's refusals. Nothing is changed.

BeforeAll {
    . "$PSScriptRoot/../actions/permissions.ps1"
}

Describe 'Targets' {
    It 'refuses drive roots and system folders' {
        { Assert-Target -Path 'C:\' } | Should -Throw '*drive root*'
        { Assert-Target -Path "$env:SystemRoot\System32" } | Should -Throw '*system folder*'
        { Assert-Target -Path $env:ProgramData } | Should -Throw '*system folder*'
    }

    It 'accepts a folder of your own' {
        Assert-Target -Path $TestDrive | Should -Be ($TestDrive.TrimEnd('\'))
    }
}
