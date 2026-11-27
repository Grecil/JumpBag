# Pester 5 tests for the permissions pack's target checks. Nothing is changed.

BeforeAll {
    . "$PSScriptRoot/../actions/permissions.ps1"
}

Describe 'Targets' {
    It 'refuses drive roots' {
        { Assert-Target -Path 'C:\' } | Should -Throw '*drive root*'
    }

    It 'accepts system folders (the plan names them as hazards)' {
        Assert-Target -Path "$env:SystemRoot\System32" | Should -Be "$env:SystemRoot\System32"
        Assert-Target -Path $env:ProgramData | Should -Be $env:ProgramData
    }

    It 'accepts a folder of your own' {
        Assert-Target -Path $TestDrive | Should -Be ($TestDrive.TrimEnd('\'))
    }
}
