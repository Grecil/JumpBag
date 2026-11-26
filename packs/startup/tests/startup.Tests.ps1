# Pester 5 tests for the startup pack, run in a CI VM. They use a placeholder Run entry
# that points at a program that doesn't exist, and remove it afterwards.

BeforeAll {
    . "$PSScriptRoot/../actions/startup.ps1"
    $Name = 'JumpBagPlaceholderStartupTest'
    $Run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
    $Approved = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'

    function Get-Flag {
        $value = Get-ItemProperty -LiteralPath $Approved -Name $Name -ErrorAction SilentlyContinue
        if ($null -eq $value) { return $null }
        return $value.$Name[0]
    }
}

Describe 'startup user items' {
    BeforeEach {
        Set-ItemProperty -LiteralPath $Run -Name $Name -Value 'C:\JumpBagPlaceholder\does-not-exist.exe'
        Remove-ItemProperty -LiteralPath $Approved -Name $Name -ErrorAction SilentlyContinue
    }

    AfterAll {
        Remove-ItemProperty -LiteralPath $Run -Name $Name -ErrorAction SilentlyContinue
        Remove-ItemProperty -LiteralPath $Approved -Name $Name -ErrorAction SilentlyContinue
    }

    It 'finds the entry' {
        UserItemExists -Name $Name -List 'Run' | Should -BeTrue
        UserItemExists -Name 'NoSuchEntry' -List 'Run' | Should -BeFalse
    }

    It 'disables and enables like Task Manager' {
        DisableUserItem -Name $Name -List 'Run'
        Get-Flag | Should -Be 3
        EnableUserItem -Name $Name -List 'Run'
        Get-Flag | Should -Be 2
    }

    It 'restores a missing StartupApproved value by removing it' {
        DisableUserItem -Name $Name -List 'Run'
        RestoreUserItem -Name $Name -List 'Run' -Captured @{ KeyExists = $true; ValueExists = $false }
        Get-Flag | Should -BeNullOrEmpty
    }
}
