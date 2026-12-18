# Pester 5 tests for the wsl pack's pure helpers and its refusals. Nothing here changes WSL.

BeforeAll {
    . "$PSScriptRoot/../actions/wsl.ps1"
}

Describe 'Folder paths' {
    It 'normalizes slashes and trailing separators' {
        ConvertTo-FolderPath -Path 'D:/WSL/Ubuntu/' | Should -Be 'D:\WSL\Ubuntu'
        ConvertTo-FolderPath -Path 'D:\WSL\Ubuntu' | Should -Be 'D:\WSL\Ubuntu'
    }
}

Describe 'Refusals' {
    It 'refuses to forget or move a distro that does not exist' {
        { CanForget -Name 'No-Such-Distro-For-Tests' } | Should -Throw '*No WSL distro*'
        { CanMove -Name 'No-Such-Distro-For-Tests' -Location 'D:\WSL\x' } | Should -Throw '*No WSL distro*'
    }

    It 'leaves Docker Desktop distros to Docker Desktop' {
        Mock Get-Distro { @{ name = 'docker-desktop'; basePath = 'C:\x'; disk = 'C:\x\ext4.vhdx'; wsl2 = $true } }
        { CanMove -Name 'docker-desktop' -Location 'D:\WSL\docker' } | Should -Throw '*Docker Desktop*'
    }

    It 'never forgets a distro whose disk still exists' {
        $disk = Join-Path $TestDrive 'ext4.vhdx'
        Set-Content -LiteralPath $disk -Value 'disk'
        Mock Get-Distro { @{ name = 'Ubuntu'; basePath = $TestDrive; disk = $disk; wsl2 = $true } }
        { CanForget -Name 'Ubuntu' } | Should -Throw '*would delete*'
    }

    It 'refuses when the folder unregister would delete still holds files' {
        $base = Join-Path $TestDrive 'distro'
        New-Item -ItemType Directory -Path $base | Out-Null
        Set-Content -LiteralPath (Join-Path $base 'notes.txt') -Value 'keep me'
        Mock Get-Distro { @{ name = 'Ubuntu'; basePath = $base; disk = (Join-Path $base 'ext4.vhdx'); wsl2 = $true } }
        { CanForget -Name 'Ubuntu' } | Should -Throw '*still holds*'
    }

    It 'allows forgetting when the disk and folder are gone' {
        Mock Get-Distro { @{ name = 'Ubuntu'; basePath = (Join-Path $TestDrive 'gone'); disk = (Join-Path $TestDrive 'gone\ext4.vhdx'); wsl2 = $true } }
        CanForget -Name 'Ubuntu' | Should -BeTrue
    }
}

Describe 'Features waiting for a restart' {
    BeforeAll {
        # A function named like the program runs instead of it.
        function dism.exe { "Error: $script:exit`nThe request is not supported."; $global:LASTEXITCODE = $script:exit }
    }

    It 'says to restart when DISM cannot add the change to ones waiting for a restart' {
        # Turning a feature on and back off, then on again before restarting, fails like this.
        $script:exit = 50
        Mock Test-Path { $true } -ParameterFilter { $Path -like '*Component Based Servicing\RebootPending' }
        { SetFeature -Feature 'VirtualMachinePlatform' -State 'on' } | Should -Throw "*can't change VirtualMachinePlatform again until it restarts*Restart, then turn VirtualMachinePlatform on."
    }

    It "shows DISM's own error when no restart is waiting" {
        $script:exit = 50
        Mock Test-Path { $false } -ParameterFilter { $Path -like '*Component Based Servicing\RebootPending' }
        { SetFeature -Feature 'VirtualMachinePlatform' -State 'on' } | Should -Throw "*DISM couldn't turn VirtualMachinePlatform on (exit 50)*"
    }

    It 'takes "done, restart needed" as success' {
        $script:exit = 3010
        (SetFeature -Feature 'VirtualMachinePlatform' -State 'off').restartNeeded | Should -BeTrue
    }
}
