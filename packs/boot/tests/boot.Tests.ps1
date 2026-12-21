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

    It 'asks for one more restart while a kept trial''s copy is still there' {
        Mock Get-BootSetting { @{ entry = '{o}'; values = @{}; trialPending = $false; trialCopyLeft = $true; trialSettings = $null } }
        { NoTrialPending } | Should -Throw '*restart once more*'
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

Describe 'Whether a recipe''s boot setting is in place' {
    It 'reads the entry Windows starts' {
        Mock Get-BootSetting { @{ entry = '{o}'; values = @{ hypervisorlaunchtype = 'Off'; testsigning = 'Yes' }; trialPending = $false; trialSettings = $null } }
        TestHypervisorIs -State 'off' | Should -BeTrue
        { TestHypervisorIs -State 'auto' } | Should -Throw "*hypervisorlaunchtype = 'Off', not 'Auto'*"
        TestTestSigningIs -State 'on' | Should -BeTrue
        { TestTestSigningIs -State 'off' } | Should -Throw "*not 'No'*"
    }

    It 'takes a value that isn''t set as its default: hypervisor off, test signing off' {
        Mock Get-BootSetting { @{ entry = '{o}'; values = @{}; trialPending = $false; trialSettings = $null } }
        TestHypervisorIs -State 'off' | Should -BeTrue
        { TestHypervisorIs -State 'auto' } | Should -Throw "*not 'Auto'*"
        TestTestSigningIs -State 'off' | Should -BeTrue
        { TestTestSigningIs -State 'on' } | Should -Throw "*not 'Yes'*"
    }

    It 'goes by a trial waiting for its restart that sets it: what the entry will have' {
        Mock Get-BootSetting { @{ entry = '{o}'; values = @{ hypervisorlaunchtype = 'Auto' }; trialPending = $true; trialSettings = @{ hypervisorlaunchtype = 'Off' } } }
        TestHypervisorIs -State 'off' | Should -BeTrue
        { TestHypervisorIs -State 'auto' } | Should -Throw "*waiting for its trial restart sets hypervisorlaunchtype = 'Off', not 'Auto'*"
        { TestTestSigningIs -State 'on' } | Should -Throw "*boot entry has testsigning = 'No', not 'Yes'*" # the trial doesn't set it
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

Describe 'The default entry' {
    BeforeEach {
        # A throwaway BCD layout: the boot manager, two Windows loaders, a trial's copy and something else.
        $script:objects = 'TestRegistry:\Objects'
        $script:windows = '{a5a30fa2-3d06-4e9f-b5f4-a01df9d1fcba}'
        $script:second = '{b2721d73-1db4-4c62-bf78-c548a880142d}'
        $script:trial = '{c3832e84-2ec5-4d73-8c89-d659b991253e}'
        function New-Loader([string] $Id, [string] $Name, [int] $Type = 0x10200003) {
            New-Item -Path "$script:objects\$Id\Description" -Force | Out-Null
            Set-ItemProperty -LiteralPath "$script:objects\$Id\Description" -Name Type -Type DWord -Value $Type
            New-Item -Path "$script:objects\$Id\Elements\12000004" -Force | Out-Null
            Set-ItemProperty -LiteralPath "$script:objects\$Id\Elements\12000004" -Name Element -Value $Name
        }
        New-Loader $script:windows 'Windows 11'
        New-Loader $script:second 'Windows 10'
        New-Loader $script:trial 'Windows 11 (JumpBag trial: hypervisor off)'
        New-Loader '{0ce4991b-e6b3-4b16-b23c-5e0d9250e5d9}' 'Memory Diagnostic' 0x10200005 # not a Windows loader
        New-Item -Path "$script:objects\{9dea862c-5cdd-4e70-acc1-f32b344d4795}\Elements\23000003" -Force | Out-Null
        Set-ItemProperty -LiteralPath "$script:objects\{9dea862c-5cdd-4e70-acc1-f32b344d4795}\Elements\23000003" -Name Element -Value $script:windows
        Mock Get-BootSetting { @{ entry = $script:windows; values = @{}; trialPending = $false; trialSettings = $null } }
    }

    It 'lists only Windows loaders, by the names in the hive' {
        $names = @(Get-BootEntries -Objects $script:objects | ForEach-Object { $_.Name })
        $names | Should -Contain 'Windows 10'
        $names | Should -Not -Contain 'Memory Diagnostic'
    }

    It 'reads the default from the boot manager' {
        Get-DefaultEntry -Objects $script:objects | Should -Be $script:windows
        (GetDefault -Objects $script:objects).entry | Should -Be $script:windows
    }

    It 'accepts another Windows, and refuses a stranger with the list of entries' {
        CanSetDefault -Entry $script:second -Objects $script:objects | Should -BeTrue
        { CanSetDefault -Entry '{00000000-0000-0000-0000-000000000000}' -Objects $script:objects } | Should -Throw '*Windows 10*'
    }

    It 'never offers a trial''s copy, which is deleted after its restart' {
        { CanSetDefault -Entry $script:trial -Objects $script:objects } | Should -Throw "*isn't a Windows entry*"
    }

    It 'refuses while a boot trial waits for its restart' {
        Mock Get-BootSetting { @{ entry = $script:windows; values = @{}; trialPending = $true; trialSettings = @{ hypervisorlaunchtype = 'Off' } } }
        { CanSetDefault -Entry $script:second -Objects $script:objects } | Should -Throw '*waiting for its trial restart*'
    }

    It 'sets it with bcdedit, checks it, and undo makes the old one the default again' {
        Mock bcdedit { $global:LASTEXITCODE = 0 }
        SetDefault -Entry $script:second
        Should -Invoke bcdedit -Times 1 -ParameterFilter { $args -contains '/default' -and $args -contains $script:second }

        TestDefault -Entry $script:windows -Objects $script:objects | Should -BeTrue
        { TestDefault -Entry $script:second -Objects $script:objects } | Should -Throw "*not $($script:second)*"

        RestoreDefault -Captured @{ entry = $script:windows }
        Should -Invoke bcdedit -Times 1 -ParameterFilter { $args -contains $script:windows }
    }
}

Describe 'Undo' {
    It 'hands the saved entry and values to Undo-BootChange' {
        Mock Undo-BootChange { 'done' }
        RestoreBootEntry -Captured @{ original = '{o}'; previous = @{ hypervisorlaunchtype = 'Auto' } }
        Should -Invoke Undo-BootChange -Times 1 -ParameterFilter { $Original -eq '{o}' -and $Previous.hypervisorlaunchtype -eq 'Auto' }
    }
}
