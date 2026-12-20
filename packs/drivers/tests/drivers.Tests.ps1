# Pester 5 tests for the drivers pack's pure helpers. Rollbacks on real devices are tested on
# hardware with the owner's consent (docs/repair-and-drivers.md).

BeforeAll {
    . "$PSScriptRoot/../actions/drivers.ps1"
}

Describe 'backup folder names' {
    It 'keeps device names readable and safe as folder names' {
        ConvertTo-SafeName -Name 'Intel(R) Wi-Fi 6 AX201 160MHz' | Should -Be 'Intel_R_ Wi-Fi 6 AX201 160MHz'
        ConvertTo-SafeName -Name 'a\b/c:d' | Should -Be 'a_b_c_d'
    }
}

Describe 'Test-Rollback' {
    BeforeAll {
        function Get-DeviceDrivers { return , @([pscustomobject] @{ DriverName = 'oem46.inf'; ClassName = 'MEDIA' }) }
        function Package([string] $Inf, [string] $Version, [string] $Date, [bool] $Installed = $false) {
            @{ Inf = $Inf; Provider = 'NVIDIA'; Version = $Version; Date = [datetime] $Date; Rank = 0xFF0000; Installed = $Installed }
        }
    }

    It 'allows going back to an older driver' {
        function Get-Packages { @((Package 'oem203.inf' '4.39.0.0' '2021-09-13'), (Package 'oem46.inf' '4.65.0.3' '2024-02-28' $true)) }
        Test-Rollback -Device 'Dev' -Classes @('Media') | Should -BeTrue
    }

    It 'refuses when Windows would switch to a newer driver that is already on the PC' {
        # Equal ranks: Windows takes the newest, 4.65.0.12, even though the older 4.39 is listed first.
        function Get-Packages { @((Package 'oem203.inf' '4.39.0.0' '2021-09-13'), (Package 'oem46.inf' '4.65.0.3' '2024-02-28' $true), (Package 'oem142.inf' '4.65.0.12' '2025-05-13')) }
        { Test-Rollback -Device 'Dev' -Classes @('Media') } | Should -Throw '*4.65.0.12*newer*'
    }
}

Describe 'RollBack' {
    BeforeAll {
        # Stubs over the real helpers and pnputil, so nothing touches the PC's drivers.
        function Get-BackupRoot { return $TestDrive }
        function Get-DeviceDrivers { return , @([pscustomobject] @{ DriverName = 'oem1.inf' }) }
        function Get-Packages { return @([pscustomobject] @{ Inf = 'oem1.inf'; Version = '1.2.3' }) }
        function pnputil.exe { $script:calls += , $args; $global:LASTEXITCODE = 0 }
    }

    BeforeEach {
        # A function named like the program runs instead of it; stop if that ever stops being true.
        if ((Get-Command pnputil.exe).CommandType -ne 'Function') { throw 'The pnputil.exe stub is not in place.' }
        $script:calls = @()
        Remove-Item -LiteralPath (Join-Path $TestDrive 'Dev') -Recurse -Force -ErrorAction SilentlyContinue
    }

    It 'exports again when an earlier export left an empty backup folder' {
        New-Item -ItemType Directory -Path (Join-Path $TestDrive 'Dev\1.2.3') -Force | Out-Null
        RollBack -Device 'Dev' | Out-Null
        $script:calls[0][0] | Should -Be '/export-driver'
    }

    It 'keeps a backup that already holds the driver' {
        $folder = Join-Path $TestDrive 'Dev\1.2.3'
        New-Item -ItemType Directory -Path $folder -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $folder 'oem1.inf') -Value ''
        RollBack -Device 'Dev' | Out-Null
        @($script:calls | Where-Object { $_[0] -eq '/export-driver' }).Count | Should -Be 0
    }
}

Describe 'Restore' {
    BeforeAll {
        function Get-BackupRoot { return $TestDrive }
        function pnputil.exe { $script:calls += , $args; $global:LASTEXITCODE = 0 }
    }

    BeforeEach {
        $script:calls = @()
    }

    It 'does not fail when the backup is missing and the driver never changed' {
        Mock GetDeviceDriver { @{ device = 'Dev'; present = $true; version = '1.2.3'; provider = 'Acme' } }
        { Restore -Device 'Dev' -Captured @{ present = $true; version = '1.2.3'; provider = 'Acme' } } | Should -Not -Throw
        $script:calls | Should -BeNullOrEmpty
    }

    It 'fails when the backup is missing and the driver version changed' {
        Mock GetDeviceDriver { @{ device = 'Dev'; present = $true; version = '1.0.0'; provider = 'Acme' } }
        { Restore -Device 'Dev' -Captured @{ present = $true; version = '1.2.3'; provider = 'Acme' } } | Should -Throw '*backup*missing*'
    }
}

Describe 'drivers.backup' {
    BeforeAll {
        function Get-BackupRoot { return $TestDrive }
    }

    BeforeEach {
        $script:BackupFolder = $null
        $script:KeptBackup = $false
    }

    It 'removes and verifies the saved day folder when undone on a later day' {
        $oldFolder = Join-Path $TestDrive 'all-2026-01-15'
        New-Item -ItemType Directory -Path $oldFolder -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $oldFolder 'oem1.inf') -Value ''
        $captured = @{ folder = $oldFolder; existed = $false }

        RemoveBackup -Captured $captured
        Test-Path -LiteralPath $oldFolder | Should -BeFalse
        $state = GetBackupState
        $state.folder | Should -Be $oldFolder
        $state.existed | Should -BeFalse
    }

    It 'does not fail when the user already deleted the backup folder' {
        $oldFolder = Join-Path $TestDrive 'all-2026-01-16'
        $captured = @{ folder = $oldFolder; existed = $false }

        { RemoveBackup -Captured $captured } | Should -Not -Throw
        $state = GetBackupState
        $state.folder | Should -Be $oldFolder
        $state.existed | Should -BeFalse
    }

    It 'does not fail when a person deleted a folder that was there before the backup' {
        $captured = @{ folder = (Join-Path $TestDrive 'all-2026-01-17'); existed = $true }
        RemoveBackup -Captured $captured
        (GetBackupState).existed | Should -BeTrue
    }

    It 'uses Gregorian year in backup folder names under non-Gregorian cultures' {
        $saved = [Threading.Thread]::CurrentThread.CurrentCulture
        try {
            [Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::GetCultureInfo('th-TH')
            $expectedYear = [datetime]::Now.ToString('yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
            (GetBackupState).folder | Should -Be (Join-Path $TestDrive "all-$expectedYear")
        }
        finally {
            [Threading.Thread]::CurrentThread.CurrentCulture = $saved
        }
    }
}
