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

Describe 'RestoreStartType' {
    It 'does not change the service or fail when start mode already matches captured state' {
        Mock Get-CimInstance { [pscustomobject] @{ StartMode = 'Auto'; DelayedAutoStart = $true } }
        Mock Set-Service { throw 'should not be called' }
        function sc.exe { throw 'should not be called' }
        { RestoreStartType -Name 'Spooler' -Captured @{ exists = $true; startMode = 'Auto'; delayedAutoStart = $true } } | Should -Not -Throw
    }

    It 'does not fail for an unsupported start mode when nothing changed' {
        Mock Get-CimInstance { [pscustomobject] @{ StartMode = 'Boot'; DelayedAutoStart = $false } }
        { RestoreStartType -Name 'SomeDriver' -Captured @{ exists = $true; startMode = 'Boot'; delayedAutoStart = $false } } | Should -Not -Throw
    }

    It 'uses sc.exe config delayed-auto for AutomaticDelayed so it works in Windows PowerShell 5.1' {
        $script:scArgs = @()
        Mock Get-CimInstance { [pscustomobject] @{ StartMode = 'Manual'; DelayedAutoStart = $false } }
        function sc.exe { $script:scArgs = $args; $global:LASTEXITCODE = 0 }
        RestoreStartType -Name 'Spooler' -Captured @{ exists = $true; startMode = 'Auto'; delayedAutoStart = $true }
        $script:scArgs | Should -Be @('config', 'Spooler', 'start=', 'delayed-auto')
    }

    It 'uses sc.exe config auto when clearing delayed auto-start' {
        $script:scArgs = @()
        Mock Get-CimInstance { [pscustomobject] @{ StartMode = 'Auto'; DelayedAutoStart = $true } }
        function sc.exe { $script:scArgs = $args; $global:LASTEXITCODE = 0 }
        RestoreStartType -Name 'Spooler' -Captured @{ exists = $true; startMode = 'Auto'; delayedAutoStart = $false }
        $script:scArgs | Should -Be @('config', 'Spooler', 'start=', 'auto')
    }
}
