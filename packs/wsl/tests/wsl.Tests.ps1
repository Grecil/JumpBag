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

    It 'refuses to forget a distro whose drive is unplugged or locked' {
        Mock Get-Distro { @{ name = 'Ubuntu'; basePath = 'E:\WSL\Ubuntu'; disk = 'E:\WSL\Ubuntu\ext4.vhdx'; wsl2 = $true } }
        Mock Test-DriveReady { $false }
        { CanForget -Name 'Ubuntu' } | Should -Throw "*drive*isn't*"
    }

    It 'refuses to forget a distro when checking the disk throws an access or I/O error' {
        $base = Join-Path $TestDrive 'locked'
        Mock Get-Distro { @{ name = 'Ubuntu'; basePath = $base; disk = (Join-Path $base 'ext4.vhdx'); wsl2 = $true } }
        Mock Test-DriveReady { $true }
        Mock Get-Item { throw [System.UnauthorizedAccessException]::new('Access denied') }
        { CanForget -Name 'Ubuntu' } | Should -Throw "*couldn't be checked*"
    }
}

Describe 'Moving a distro' {
    BeforeAll {
        # Invoke-WslManagement is the engine's cmdlet; a function stands in for it here.
        function Invoke-WslManagement { param($Operation, $Distro, $Location, [switch] $AllowFailure)
            $script:calls += $Operation
            switch ($Operation) {
                'Running' { $script:running }
                'Move' { if ($script:busy -gt 0) { $script:busy--; throw 'wsl --manage one --move failed: Error code: Wsl/Service/MoveDistro/ERROR_SHARING_VIOLATION' } }
            } }
        Mock Start-Sleep { }
    }
    BeforeEach { $script:calls = @() }

    It 'shuts WSL down when no other distro runs, so the disk is free at once' {
        $script:running = 'There are no running distributions.'; $script:busy = 0
        Move-DistroTo -Name 'one' -Location 'D:\WSL\one'
        $script:calls | Should -Be @('Terminate', 'Running', 'Shutdown', 'Move')
    }

    It 'leaves other running distros alone and waits for WSL to let go of the disk' {
        $script:running = "docker-desktop`r`nUbuntu`r`n"; $script:busy = 2
        Move-DistroTo -Name 'one' -Location 'D:\WSL\one'
        $script:calls | Should -Not -Contain 'Shutdown'
        @($script:calls | Where-Object { $_ -eq 'Move' }).Count | Should -Be 3
    }

    It 'says what holds the disk when waiting does not help' {
        $script:running = 'Ubuntu'; $script:busy = 1000
        { Move-DistroTo -Name 'one' -Location 'D:\WSL\one' -WaitSeconds 0 } | Should -Throw '*another distro keeps WSL running*wsl.shutdown*'
    }

    It 'passes other failures straight on' {
        $script:running = ''; $script:busy = 0
        function Invoke-WslManagement { param($Operation, $Distro, $Location, [switch] $AllowFailure) if ($Operation -eq 'Move') { throw 'wsl --manage failed: disk full' } }
        { Move-DistroTo -Name 'one' -Location 'D:\WSL\one' } | Should -Throw '*disk full*'
    }
}

Describe 'Updating WSL' {
    BeforeAll {
        function dism.exe { "Feature Name : Microsoft-Windows-Subsystem-Linux`r`nState : $script:state`r`n"; $global:LASTEXITCODE = 0 }
        Mock Test-Path { $script:installed } -ParameterFilter { $LiteralPath -like '*\WSL\wsl.exe' }
    }

    It 'says to install WSL when there is none to update' {
        $script:installed = $false; $script:state = 'Disabled'
        { CanUpdate } | Should -Throw "*isn't installed*wsl --install*"
    }

    It 'updates the WSL built into Windows' {
        $script:installed = $false; $script:state = 'Enabled'
        CanUpdate | Should -BeTrue
    }

    It 'updates an installed WSL' {
        $script:installed = $true; $script:state = 'Disabled'
        CanUpdate | Should -BeTrue
    }

    It 'asks for a restart when WSL was just turned on' {
        $script:installed = $false; $script:state = 'Enable Pending'
        { CanUpdate } | Should -Throw '*restart*'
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
