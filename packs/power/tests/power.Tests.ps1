# Pester 5 tests for the power pack. powercfg is mocked, so nothing changes.

BeforeAll {
    . "$PSScriptRoot/../actions/power.ps1"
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
