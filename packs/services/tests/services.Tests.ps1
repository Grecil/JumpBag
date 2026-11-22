# Pester 5 tests for the services pack. They check the start-type mapping only;
# changing real services is left to engine tests in a CI VM.

BeforeAll {
    . "$PSScriptRoot/../actions/services.ps1"
}

Describe 'start types' {
    It 'maps friendly names to Set-Service values' {
        ConvertTo-StartupType -StartType 'AutomaticDelayed' | Should -Be 'AutomaticDelayedStart'
        ConvertTo-StartupType -StartType 'Disabled' | Should -Be 'Disabled'
    }

    It 'rejects unknown start types' {
        { ConvertTo-StartupType -StartType 'Boot' } | Should -Throw
    }
}
