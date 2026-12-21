# Pester 5 tests for the persistence pack. Nothing real is changed: every Winlogon function is handed Pester's
# throwaway TestRegistry keys explicitly (the defaults are the real keys, so a test must never rely on them).

BeforeAll {
    . "$PSScriptRoot/../actions/persistence.ps1"
}

Describe 'Winlogon' {
    BeforeEach {
        $script:machine = 'TestRegistry:\Winlogon'
        $script:user = 'TestRegistry:\UserWinlogon'
        New-Item -Path $script:machine -Force | Out-Null
        Set-ItemProperty -LiteralPath $script:machine -Name Shell -Value 'explorer.exe'
        Set-ItemProperty -LiteralPath $script:machine -Name Userinit -Value (Get-WindowsUserinit)
    }

    It 'is clean with Windows'' own values and no per-user shell' {
        Test-WinlogonIsWindows -Machine $script:machine -User $script:user | Should -BeTrue
        { CanResetWinlogon -Machine $script:machine -User $script:user } | Should -Throw '*nothing to clean up*'
    }

    It 'resets a hijacked Userinit and a per-user shell' {
        Set-ItemProperty -LiteralPath $script:machine -Name Userinit -Value "$(Get-WindowsUserinit)C:\Users\Public\evil.exe,"
        New-Item -Path $script:user -Force | Out-Null
        Set-ItemProperty -LiteralPath $script:user -Name Shell -Value 'C:\Users\Public\shell.exe'
        CanResetWinlogon -Machine $script:machine -User $script:user | Should -BeTrue

        ResetWinlogon -Machine $script:machine -User $script:user

        TestWinlogon -Machine $script:machine -User $script:user | Should -BeTrue
    }
}

Describe 'AppInit_DLLs' {
    BeforeEach {
        $script:roots = @('TestRegistry:\Windows', 'TestRegistry:\Wow')
        foreach ($root in $script:roots) {
            New-Item -Path $root -Force | Out-Null
            Set-ItemProperty -LiteralPath $root -Name AppInit_DLLs -Type String -Value ''
            Set-ItemProperty -LiteralPath $root -Name LoadAppInit_DLLs -Type DWord -Value 0
        }
    }

    It 'is clear with nothing set and loading off' {
        Test-AppInitIsClear -Roots $script:roots | Should -BeTrue
        { CanClearAppInit -Roots $script:roots } | Should -Throw '*nothing to clean up*'
    }

    # Caught in Windows Sandbox: the saved list came back as one item, so a clean PC looked unclean and the check
    # after clearing always failed.
    It 'finds a DLL loaded in one view and clears it' {
        Set-ItemProperty -LiteralPath $script:roots[1] -Name AppInit_DLLs -Type String -Value 'C:\Users\Public\hook.dll'
        Set-ItemProperty -LiteralPath $script:roots[1] -Name LoadAppInit_DLLs -Type DWord -Value 1
        CanClearAppInit -Roots $script:roots | Should -BeTrue

        ClearAppInit -Roots $script:roots

        TestAppInitClear -Roots $script:roots | Should -BeTrue
    }
}

Describe 'Image File Execution Options' {
    BeforeEach {
        $script:roots = @('TestRegistry:\Ifeo', 'TestRegistry:\IfeoWow')
        foreach ($root in $script:roots) { New-Item -Path "$root\sethc.exe" -Force | Out-Null }
    }

    It 'refuses a program with no debugger' {
        { CanRemoveDebugger -Exe 'sethc.exe' -Roots $script:roots } | Should -Throw '*nothing to remove*'
    }

    It 'removes a debugger from both views' {
        Set-ItemProperty -LiteralPath "$($script:roots[0])\sethc.exe" -Name Debugger -Type String -Value 'C:\Users\Public\x.exe'
        Set-ItemProperty -LiteralPath "$($script:roots[1])\sethc.exe" -Name Debugger -Type ExpandString -Value '%windir%\system32\cmd.exe'
        CanRemoveDebugger -Exe 'sethc.exe' -Roots $script:roots | Should -BeTrue

        RemoveDebugger -Exe 'sethc.exe' -Roots $script:roots

        TestNoDebugger -Exe 'sethc.exe' -Roots $script:roots | Should -BeTrue
    }

    It 'takes only a program''s file name' {
        { Assert-ProgramName -Exe 'sethc.exe' } | Should -Not -Throw
        { Assert-ProgramName -Exe '..\x.exe' } | Should -Throw
        { Assert-ProgramName -Exe 'sethc' } | Should -Throw
    }
}
