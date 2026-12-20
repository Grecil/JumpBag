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

    It 'sets each type' {
        SetValue -Path $Key -Name 'S' -Type 'String' -Value 'hello'
        SetValue -Path $Key -Name 'D' -Type 'DWord' -Value '1'
        SetValue -Path $Key -Name 'M' -Type 'MultiString' -Value 'a,b'
        SetValue -Path $Key -Name 'B' -Type 'Binary' -Value '3,0,0,0'
        (Get-ItemProperty $Key).S | Should -Be 'hello'
        (Get-ItemProperty $Key).D | Should -Be 1
        (Get-ItemProperty $Key).M | Should -Be @('a', 'b')
        (Get-ItemProperty $Key).B | Should -Be @(3, 0, 0, 0)
    }

    It 'rejects badly formatted numbers before changing anything' {
        { SetValue -Path $Key -Name 'D' -Type 'DWord' -Value '0x10' } | Should -Throw '*decimal*'
        Test-Path $Key | Should -BeFalse
    }

    It 'removes a key it created on restore' {
        SetValue -Path $Key -Name 'S' -Type 'String' -Value 'x'
        RestoreValue -Path $Key -Name 'S' -Captured @{ KeyExists = $false; ValueExists = $false }
        Test-Path $Key | Should -BeFalse
    }

    It 'restores the previous value and type' {
        SetValue -Path $Key -Name 'V' -Type 'DWord' -Value '5'
        SetValue -Path $Key -Name 'V' -Type 'String' -Value 'changed'
        RestoreValue -Path $Key -Name 'V' -Captured @{ KeyExists = $true; ValueExists = $true; Kind = 'DWord'; Value = 5 }
        (Get-ItemProperty $Key).V | Should -Be 5
        (Get-Item $Key).GetValueKind('V') | Should -Be 'DWord'
    }

    It 'sets, detects, deletes and restores the (default) value' {
        SetValue -Path $Key -Name '(default)' -Type 'String' -Value 'initial'
        ValueExists -Path $Key -Name '(default)' | Should -BeTrue
        DeleteValue -Path $Key -Name '(default)'
        ValueExists -Path $Key -Name '(default)' | Should -BeFalse
        RestoreValue -Path $Key -Name '(default)' -Captured @{ KeyExists = $true; ValueExists = $true; Kind = 'String'; Value = 'initial' }
        ValueExists -Path $Key -Name '(default)' | Should -BeTrue
        (Get-Item -LiteralPath $Key).GetValue('') | Should -Be 'initial'
    }

    It 'removes a key created solely for (default) on restore' {
        SetValue -Path $Key -Name '(default)' -Type 'String' -Value 'only'
        RestoreValue -Path $Key -Name '(default)' -Captured @{ KeyExists = $false; ValueExists = $false }
        Test-Path -LiteralPath $Key | Should -BeFalse
    }

    It 'restores REG_NONE values with bytes and empty bytes' {
        New-Item -Path $Key -Force | Out-Null
        RestoreValue -Path $Key -Name 'NoneBytes' -Captured @{ KeyExists = $true; ValueExists = $true; Kind = 'None'; Value = @(1, 2, 3) }
        (Get-Item -LiteralPath $Key).GetValueKind('NoneBytes') | Should -Be 'None'
        (Get-Item -LiteralPath $Key).GetValue('NoneBytes') | Should -Be @([byte]1, [byte]2, [byte]3)

        RestoreValue -Path $Key -Name 'NoneEmpty' -Captured @{ KeyExists = $true; ValueExists = $true; Kind = 'None'; Value = @() }
        (Get-Item -LiteralPath $Key).GetValueKind('NoneEmpty') | Should -Be 'None'
        @((Get-Item -LiteralPath $Key).GetValue('NoneEmpty')).Count | Should -Be 0
    }

    It 'does not fail when restoring a missing key that still does not exist' {
        { RestoreValue -Path 'HKCU:\Software\JumpBagPlaceholder\DoesNotExist' -Name 'X' -Captured @{ KeyExists = $false; ValueExists = $false } } | Should -Not -Throw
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
