# Pester 5 tests for the debloat pack. The real remove-and-restore test runs only when
# JUMPBAG_RUN_DEBLOAT_TEST=1 (set in CI on a fresh VM), so contributor runs leave Solitaire alone.

BeforeAll {
    . "$PSScriptRoot/../actions/debloat.ps1"
}

Describe 'debloat' {
    It 'maps app keys to package names' {
        Get-AppPackageName -App 'clipchamp' | Should -Be 'Clipchamp.Clipchamp'
        { Get-AppPackageName -App 'calculator' } | Should -Throw
    }

    It 'refuses apps that are not installed' {
        Mock Get-AppxPackage { $null }
        { CanRemoveApp -App 'solitaire' } | Should -Throw '*isn''t installed*'
    }

    It 'finds the copy Windows keeps when its path starts with %SYSTEMDRIVE%, as on Windows 10' {
        $script:Store = 'TestRegistry:\Applications'
        New-Item -Path "$script:Store\Test.App_1.0_neutral_~_x" -Force | New-ItemProperty -Name Path -Value '%SystemRoot%\win.ini' | Out-Null
        New-Item -Path "$script:Store\Test.Gone_1.0_neutral_~_x" -Force | New-ItemProperty -Name Path -Value '%SystemRoot%\gone.xml' | Out-Null
        Get-ProvisionedEntry -PackageName 'Test.App' | Should -Be 'Test.App_1.0_neutral_~_x'
        Get-ProvisionedEntry -PackageName 'Test.Gone' | Should -BeNullOrEmpty
    }

    It 'removes and restores a provisioned app' -Skip:($env:JUMPBAG_RUN_DEBLOAT_TEST -ne '1' -or $null -eq (Get-AppxPackage -Name 'Microsoft.MicrosoftSolitaireCollection')) {
        CanRemoveApp -App 'solitaire' | Should -BeTrue
        $captured = AppState -App 'solitaire'
        RemoveApp -App 'solitaire'
        AppIsRemoved -App 'solitaire' | Should -BeTrue
        RestoreApp -Captured $captured
        AppIsRemoved -App 'solitaire' | Should -BeFalse
    }
}
