# Pester 5 tests for the time pack's guards. Nothing is changed.

BeforeAll {
    . "$PSScriptRoot/../actions/time.ps1"
}

Describe 'Time zone' {
    It 'refuses ids Windows does not have' {
        Mock Test-AutomaticTimeZone { $false }
        { CanSetZone -Id 'Mars Standard Time' } | Should -Throw "*isn't a Windows time zone id*"
    }

    It 'refuses while the zone is set automatically' {
        Mock Test-AutomaticTimeZone { $true }
        { CanSetZone -Id 'UTC' } | Should -Throw '*time.auto-zone.disable*'
    }
}
