# Pester 5 tests for the power pack. powercfg is mocked, so nothing changes.

BeforeAll {
    . "$PSScriptRoot/../actions/power.ps1"
}

Describe 'hibernation' {
    It 'leaves powercfg alone when hibernation is already as it was saved' {
        # A PC that can't hibernate fails every powercfg call, and a failed rollback stops all further changes.
        Mock powercfg { throw 'not called' }
        Mock Get-HibernationEnabled { $true }
        { RestoreHibernation -Captured @{ enabled = $true } } | Should -Not -Throw
    }

    It 'puts hibernation back when it changed' {
        Mock Get-HibernationEnabled { $true }
        Mock Set-Hibernation { }
        RestoreHibernation -Captured @{ enabled = $false }
        Should -Invoke Set-Hibernation -Times 1 -ParameterFilter { $On -eq $false }
    }
}

Describe 'power plans' {
    It 'knows the built-in plan GUIDs' {
        Get-PlanGuid -Plan 'balanced' | Should -Be '381b4222-f694-41f0-9685-ff5bb260df2e'
        { Get-PlanGuid -Plan 'ultimate' } | Should -Throw
    }

    It 'reads the GUID from powercfg output' {
        Get-GuidFromText -Text 'Power Scheme GUID: 381B4222-F694-41F0-9685-FF5BB260DF2E  (Balanced)' |
            Should -Be '381b4222-f694-41f0-9685-ff5bb260df2e'
    }

    It 'refuses a plan this PC does not offer' {
        Mock powercfg { 'Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced) *' }
        { PlanExists -Plan 'high-performance' } | Should -Throw '*doesn''t offer*'
        PlanExists -Plan 'balanced' | Should -BeTrue
    }
}
