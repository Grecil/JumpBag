# Pester 5 tests for the updates pack's guards. Nothing is changed; the engine tests run the actions.

BeforeAll {
    . "$PSScriptRoot/../actions/updates.ps1"
}

Describe 'Active hours' {
    It 'counts hours past midnight' {
        Get-ActiveSpan -Start 8 -End 2 | Should -Be 18
        Get-ActiveSpan -Start 9 -End 17 | Should -Be 8
    }

    It 'refuses more than 18 hours, equal hours and hours out of range' {
        { CanSetActiveHours -Start 6 -End 2 } | Should -Throw '*at most 18*'
        { CanSetActiveHours -Start 9 -End 9 } | Should -Throw '*must differ*'
        { CanSetActiveHours -Start 9 -End 24 } | Should -Throw '*0 to 23*'
    }
}

Describe 'Pausing' {
    It 'allows 1 to 5 weeks, like Settings' {
        CanPause -Weeks 5 | Should -BeTrue
        { CanPause -Weeks 0 } | Should -Throw
        { CanPause -Weeks 6 } | Should -Throw
    }

    It 'writes times in the UTC form Windows uses' {
        Format-UtcTime -Time ([datetime]::new(2026, 1, 2, 3, 4, 5, [DateTimeKind]::Utc)) | Should -Be '2026-01-02T03:04:05Z'
    }

    It 'writes Gregorian invariant UTC times under non-Gregorian and dot-separator cultures' {
        $saved = [Threading.Thread]::CurrentThread.CurrentCulture
        $time = [datetime]::new(2026, 1, 2, 3, 4, 5, [DateTimeKind]::Utc)
        try {
            foreach ($cultureName in @('th-TH', 'ar-SA', 'fi-FI')) {
                [Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::GetCultureInfo($cultureName)
                Format-UtcTime -Time $time | Should -Be '2026-01-02T03:04:05Z' -Because $cultureName
            }
        }
        finally {
            [Threading.Thread]::CurrentThread.CurrentCulture = $saved
        }
    }

    It 'rejects pause expiry dates that are not in the exact UTC form' {
        foreach ($bad in @('2569-12-30T10:00:00Z', '2099-01-02T03.04.05Z', 'not-a-date', '')) {
            Mock Get-UxValues { @{ PauseUpdatesExpiryTime = $bad } }
            { TestPaused } | Should -Throw "*aren't paused*" -Because $bad
        }
    }

    It 'accepts a future pause expiry date in the exact UTC form' {
        $future = (Get-Date).ToUniversalTime().AddDays(7).ToString('yyyy-MM-ddTHH:mm:ssZ', [Globalization.CultureInfo]::InvariantCulture)
        Mock Get-UxValues { @{ PauseUpdatesExpiryTime = $future } }
        TestPaused | Should -BeTrue
    }
}
