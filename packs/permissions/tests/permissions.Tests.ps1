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

Describe 'Your SID' {
    BeforeAll {
        # Get-ItemSecurity lives in the engine; a stand-in here so it can be mocked.
        function Get-ItemSecurity { param([switch] $CurrentUser) }
    }

    It 'accepts a work or school (Entra ID) account' {
        Mock Get-ItemSecurity { 'S-1-12-1-111-222-333-444' }
        Get-MySid | Should -Be 'S-1-12-1-111-222-333-444'
    }
}
