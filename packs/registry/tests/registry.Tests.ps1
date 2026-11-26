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
}
