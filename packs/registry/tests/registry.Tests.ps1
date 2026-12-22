# Pester 5 tests for the registry pack, using a placeholder key that is removed afterwards.

BeforeAll {
    . "$PSScriptRoot/../actions/registry.ps1"
    $Key = 'HKCU:\Software\JumpBagPlaceholder\RegistryPackTest'
}

Describe 'registry values' {
    AfterEach { Remove-Item -LiteralPath $Key -Recurse -Force -ErrorAction SilentlyContinue }

    It 'accepts paths with or without the drive colon' {
        Resolve-RegistryPath -Path 'HKCU\Software\X' | Should -Be 'HKCU:\Software\X'
        Resolve-RegistryPath -Path 'HKEY_LOCAL_MACHINE\Software\X\' | Should -Be 'HKLM:\Software\X'
    }

    It 'accepts forward slashes, as the engine does' {
        Resolve-RegistryPath -Path 'HKCU/Software/X' | Should -Be 'HKCU:\Software\X'
    }

    It 'detects and deletes the (default) value' {
        New-Item -Path $Key -Value 'initial' -Force | Out-Null
        ValueExists -Path $Key -Name '(default)' | Should -BeTrue
        DeleteValue -Path $Key -Name '(default)'
        ValueExists -Path $Key -Name '(default)' | Should -BeFalse
    }
}

Describe 'ownership of protected keys' {
    BeforeAll {
        # JumpBag's cmdlets live in the engine; stand-ins here so the calls can be checked.
        function Get-RegistryKeySecurity { param([string] $Path) }
        function Set-RegistryKeySecurity { param([string] $Path, [switch] $TakeOwnership, [string] $Sddl) }
    }

    It 'refuses a key that does not exist' {
        { CanTakeOwnership -Path 'HKCU:\Software\JumpBagPlaceholder\Missing' } | Should -Throw '*does not exist*'
    }

    It 'refuses a key Administrators already own with full control' {
        New-Item -Path $Key -Force | Out-Null
        Mock Test-AdministratorsHaveFullControl { $true }
        { CanTakeOwnership -Path $Key } | Should -Throw '*nothing to take*'
        Remove-Item -LiteralPath $Key -Recurse -Force
    }

    It 'takes ownership, and puts the saved security back on undo' {
        Mock Set-RegistryKeySecurity { }
        TakeOwnership -Path 'HKLM:\SOFTWARE\X'
        Should -Invoke Set-RegistryKeySecurity -Times 1 -ParameterFilter { $TakeOwnership -and $Path -eq 'HKLM:\SOFTWARE\X' }
        RestoreKeySecurity -Path 'HKLM:\SOFTWARE\X' -Captured @{ sddl = 'O:S-1-5-80-1D:P(A;;KR;;;BA)'; owner = 'NT SERVICE\TrustedInstaller' }
        Should -Invoke Set-RegistryKeySecurity -Times 1 -ParameterFilter { $Sddl -eq 'O:S-1-5-80-1D:P(A;;KR;;;BA)' -and -not $TakeOwnership }
    }

    It 'fails verify when Administrators did not get the key' {
        Mock Test-AdministratorsHaveFullControl { $false }
        { TestOwnedByAdministrators -Path 'HKLM:\SOFTWARE\X' } | Should -Throw "*don't own*"
    }
}
