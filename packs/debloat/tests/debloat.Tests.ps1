# Pester 5 tests for the debloat pack. On a fresh CI VM they remove and restore a real
# preinstalled app (Microsoft Solitaire Collection) when it is present.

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

    It 'removes and restores a provisioned app' -Skip:($null -eq (Get-AppxPackage -Name 'Microsoft.MicrosoftSolitaireCollection')) {
        CanRemoveApp -App 'solitaire' | Should -BeTrue
        $captured = AppState -App 'solitaire'
        RemoveApp -App 'solitaire'
        AppIsRemoved -App 'solitaire' | Should -BeTrue
        RestoreApp -Captured $captured
        AppIsRemoved -App 'solitaire' | Should -BeFalse
    }
}
