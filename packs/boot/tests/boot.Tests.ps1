# Pester 5 tests for the boot pack's scripts. The boot store is never touched: the JumpBag cmdlets and bcdedit are
# mocked. The engine's own tests cover the trial (BootTrialTests).

BeforeAll {
    function bcdedit { }
    function Get-BootSetting { param([string[]] $Names) }
    function Start-BootTrial { param([hashtable] $Settings, [string] $Description) }
    function Undo-BootChange { param([string] $Original, [hashtable] $Previous) }
    function Confirm-SecureBootUEFI { }
    . "$PSScriptRoot/../actions/boot.ps1"
}

Describe 'The hypervisor' {
    It 'tries Off on a copy of the entry' {
        Mock Start-BootTrial { return @{ trial = '{t}' } }
        SetHypervisor -State 'off'
        Should -Invoke Start-BootTrial -Times 1 -ParameterFilter { $Settings.hypervisorlaunchtype -eq 'Off' }
    }

    It 'is armed only when the trial entry has the value' {
        Mock Get-BootSetting { @{ entry = '{o}'; values = @{}; trialPending = $true; trialSettings = @{ hypervisorlaunchtype = 'Off' } } }
        TestHypervisorArmed -State 'off' | Should -BeTrue
        { TestHypervisorArmed -State 'auto' } | Should -Throw "*not 'Auto'*"
    }

    It 'is not armed without a trial' {
        Mock Get-BootSetting { @{ entry = '{o}'; values = @{}; trialPending = $false; trialSettings = $null } }
        { TestHypervisorArmed -State 'off' } | Should -Throw '*No boot trial*'
    }
}

Describe 'Test signing' {
    It 'refuses with Secure Boot on' {
        Mock Confirm-SecureBootUEFI { $true }
        { CanSetTestSigning -State 'on' } | Should -Throw '*Secure Boot*'
    }

    It 'lets bcdedit decide when Secure Boot can''t be read' {
        Mock Confirm-SecureBootUEFI { throw 'not UEFI' }
        CanSetTestSigning -State 'on' | Should -BeTrue
    }

    It 'can always be turned off' {
        Mock Confirm-SecureBootUEFI { $true }
        CanSetTestSigning -State 'off' | Should -BeTrue
    }
}

Describe 'One trial at a time' {
    It 'refuses while another boot change waits for its restart' {
        Mock Get-BootSetting { @{ entry = '{o}'; values = @{}; trialPending = $true; trialSettings = @{ hypervisorlaunchtype = 'Off' } } }
        { NoTrialPending } | Should -Throw '*waiting for its trial restart*'
        Mock Confirm-SecureBootUEFI { $false }
        { CanSetTestSigning -State 'off' } | Should -Throw '*waiting for its trial restart*'
    }
}

Describe 'Test signing, tried once' {
    It 'tries Yes on a copy of the entry' {
        Mock Start-BootTrial { return @{ trial = '{t}' } }
        SetTestSigning -State 'on'
        Should -Invoke Start-BootTrial -Times 1 -ParameterFilter { $Settings.testsigning -eq 'Yes' }
    }

    It 'is armed only with the value asked for' {
        Mock Get-BootSetting { @{ entry = '{o}'; values = @{}; trialPending = $true; trialSettings = @{ testsigning = 'Yes' } } }
        TestTestSigningArmed -State 'on' | Should -BeTrue
        { TestTestSigningArmed -State 'off' } | Should -Throw "*not 'No'*"
    }
}

Describe 'The boot menu timeout' {
    It 'reads the timeout from the BCD hive, whatever the display language' {
        Mock Get-ItemProperty { [pscustomobject] @{ Element = [byte[]] (30, 0, 0, 0, 0, 0, 0, 0) } }
        Get-MenuTimeout | Should -Be 30
    }

    It 'is null when no timeout is set' {
        Mock Get-ItemProperty { $null }
        Get-MenuTimeout | Should -BeNullOrEmpty
    }

    It 'checks the value it set' {
        Mock Get-ItemProperty { [pscustomobject] @{ Element = [byte[]] (5, 0, 0, 0, 0, 0, 0, 0) } }
        TestTimeout -Seconds 5 | Should -BeTrue
        { TestTimeout -Seconds 10 } | Should -Throw '*not 10*'
    }

    It 'removes the timeout on undo when there was none' {
        Mock bcdedit { $global:LASTEXITCODE = 0 }
        RestoreTimeout -Captured @{ seconds = $null }
        Should -Invoke bcdedit -Times 1 -ParameterFilter { $args -contains '/deletevalue' }
    }

    It 'puts the old timeout back' {
        Mock bcdedit { $global:LASTEXITCODE = 0 }
        RestoreTimeout -Captured @{ seconds = 30 }
        Should -Invoke bcdedit -Times 1 -ParameterFilter { $args -contains '/timeout' -and $args -contains 30 }
    }
}

Describe 'Undo' {
    It 'hands the saved entry and values to Undo-BootChange' {
        Mock Undo-BootChange { 'done' }
        RestoreBootEntry -Captured @{ original = '{o}'; previous = @{ hypervisorlaunchtype = 'Auto' } }
        Should -Invoke Undo-BootChange -Times 1 -ParameterFilter { $Original -eq '{o}' -and $Previous.hypervisorlaunchtype -eq 'Auto' }
    }
}
