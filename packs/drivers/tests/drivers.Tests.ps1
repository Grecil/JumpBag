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

Describe 'Assert-TrustedBackup' {
    BeforeAll {
        # Stands in for JumpBag's own class, which SecurityTests checks: a path is its own answer here.
        if (-not ('JumpBag.Core.Safety.OtherWriters' -as [type])) {
            Add-Type -TypeDefinition 'namespace JumpBag.Core.Safety { public static class OtherWriters { public static string Check(string path) { return path; } } }'
        }
    }

    It 'names a link that leads nowhere, not another account' {
        { Assert-TrustedBackup -Path "C:\a is a link that can't be followed: C:\b doesn't exist or can't be reached." } |
            Should -Throw "*can't be checked, so it isn't used: *Remove the link, or point it to a folder that exists."
    }

    It 'names another account that can change it' {
        { Assert-TrustedBackup -Path 'C:\a can be changed by PC\other.' } | Should -Throw "*can be changed by another account, so it isn't used: *"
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
        function Secure-BackupRoot { param([string] $Root) $script:securedRoots += $Root }
        function Assert-TrustedBackup { param([string] $Path) $script:checkedBackups += $Path }
        function pnputil.exe { $script:calls += , $args; $global:LASTEXITCODE = 0 }
    }

    BeforeEach {
        # A function named like the program runs instead of it; stop if that ever stops being true.
        if ((Get-Command pnputil.exe).CommandType -ne 'Function') { throw 'The pnputil.exe stub is not in place.' }
        $script:calls = @()
        $script:securedRoots = @()
        $script:checkedBackups = @()
        Remove-Item -LiteralPath (Join-Path $TestDrive 'Dev') -Recurse -Force -ErrorAction SilentlyContinue
    }

    It 'exports again when an earlier export left an empty backup folder' {
        New-Item -ItemType Directory -Path (Join-Path $TestDrive 'Dev\1.2.3') -Force | Out-Null
        RollBack -Device 'Dev' | Out-Null
        $script:securedRoots | Should -Be @($TestDrive)
        $script:calls[0][0] | Should -Be '/export-driver'
        $script:RemovedVersion | Should -Be '1.2.3'
    }

    It 'keeps a backup that already holds the driver after verifying it is trusted' {
        $folder = Join-Path $TestDrive 'Dev\1.2.3'
        New-Item -ItemType Directory -Path $folder -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $folder 'oem1.inf') -Value ''
        RollBack -Device 'Dev' | Out-Null
        $script:securedRoots | Should -Be @($TestDrive)
        $script:checkedBackups | Should -Be @($folder)
        @($script:calls | Where-Object { $_[0] -eq '/export-driver' }).Count | Should -Be 0
    }

    It 'refuses to trust an existing backup that another account can change' {
        $folder = Join-Path $TestDrive 'Dev\1.2.3'
        New-Item -ItemType Directory -Path $folder -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $folder 'oem1.inf') -Value ''
        Mock Assert-TrustedBackup { throw "The driver backup '$Path' can be changed by another account, so it isn't used: test" }

        $caught = $null
        try { RollBack -Device 'Dev' | Out-Null } catch { $caught = $_.Exception.Message }
        $caught | Should -Not -BeNullOrEmpty
        $caught.Contains($folder) | Should -BeTrue
        $caught | Should -Match 'another account'
        $script:calls | Should -BeNullOrEmpty
    }

    It 'checks a new backup too and keeps the driver when another account can change it' {
        $folder = Join-Path $TestDrive 'Dev\1.2.3'
        Mock Assert-TrustedBackup { throw "The driver backup '$Path' can be changed by another account, so it isn't used: test" }

        $caught = $null
        try { RollBack -Device 'Dev' | Out-Null } catch { $caught = $_.Exception.Message }
        $caught | Should -Not -BeNullOrEmpty
        $caught.Contains($folder) | Should -BeTrue
        $script:calls[0][0] | Should -Be '/export-driver'
        @($script:calls | Where-Object { $_[0] -eq '/delete-driver' }).Count | Should -Be 0
    }
}

Describe 'RollBack when securing the backup root moved folders aside' {
    BeforeAll {
        # The real Secure-BackupRoot runs. Only WatchFolder.Secure, behind Protect-BackupRoot, is replaced.
        function Get-BackupRoot { return $TestDrive }
        function Protect-BackupRoot { param([string] $Root) return @("$Root.not-ours-1234") }
        function Get-DeviceDrivers { return , @([pscustomobject] @{ DriverName = 'oem1.inf' }) }
        function Get-Packages { return @([pscustomobject] @{ Inf = 'oem1.inf'; Version = '1.2.3' }) }
        function Assert-TrustedBackup { param([string] $Path) }
        function pnputil.exe { $script:calls += , $args; $global:LASTEXITCODE = 0 }
    }

    BeforeEach {
        if ((Get-Command pnputil.exe).CommandType -ne 'Function') { throw 'The pnputil.exe stub is not in place.' }
        $script:calls = @()
    }

    It 'stops before removing the driver and names where the old backups went' {
        $caught = $null
        try { RollBack -Device 'Dev' | Out-Null } catch { $caught = $_.Exception.Message }
        $caught | Should -Not -BeNullOrEmpty
        $caught.Contains("$TestDrive.not-ours-1234") | Should -BeTrue
        $caught | Should -Match 'No driver was changed'
        $caught | Should -Not -Match 'Nothing was changed'
        @($script:calls | Where-Object { $_[0] -eq '/delete-driver' }).Count | Should -Be 0
    }
}

Describe 'TestRolledBack' {
    BeforeAll {
        function Get-BackupRoot { return $TestDrive }
        function Wait-Started { param([string] $Device) return [pscustomobject] @{ DriverName = 'oem2.inf' } }
        function Get-Packages { return @(@{ Version = '4.0'; Installed = $true }) }
        New-Item -ItemType Directory -Path (Join-Path $TestDrive 'Dev\5.0') -Force | Out-Null
    }

    It 'fails when the same version is back, whatever older backups exist' {
        $script:RemovedVersion = '4.0'
        { TestRolledBack -Device 'Dev' } | Should -Throw '*still uses 4.0*'
    }

    It 'fails when no driver is marked as installed' {
        function Get-Packages { return @(@{ Version = '3.0'; Installed = $false }) }
        $script:RemovedVersion = '4.0'
        { TestRolledBack -Device 'Dev' } | Should -Throw "*couldn't be read*"
    }

    It 'passes when another version runs' {
        $script:RemovedVersion = '4.1'
        TestRolledBack -Device 'Dev' | Should -BeTrue
    }
}

Describe 'Restore' {
    BeforeAll {
        function Get-BackupRoot { return $TestDrive }
        function Secure-BackupRoot { throw 'Secure-BackupRoot must not be called in Restore.' }
        function Assert-TrustedBackup { param([string] $Path) $script:checkedBackups += $Path }
        function Wait-Started { param([string] $Device) return $null }
        function pnputil.exe { $script:calls += , $args; $global:LASTEXITCODE = 0 }
    }

    BeforeEach {
        $script:calls = @()
        $script:checkedBackups = @()
        Remove-Item -LiteralPath (Join-Path $TestDrive 'Dev') -Recurse -Force -ErrorAction SilentlyContinue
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

    It 'names a folder moved aside when the backup is missing' {
        function Get-BackupRoot { Join-Path $TestDrive 'JumpBag\driver-backups' }
        New-Item -ItemType Directory -Path "$TestDrive\JumpBag.not-ours-1\driver-backups" -Force | Out-Null
        Mock GetDeviceDriver { @{ present = $true; version = '1.0.0'; provider = 'Acme' } }
        { Restore -Device 'Dev' -Captured @{ present = $true; version = '1.2.3'; provider = 'Acme' } } | Should -Throw '*JumpBag.not-ours-1*'
    }

    It 'checks backup trust before calling pnputil to reinstall' {
        $folder = Join-Path $TestDrive 'Dev\1.2.3'
        New-Item -ItemType Directory -Path $folder -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $folder 'oem1.inf') -Value ''
        Mock GetDeviceDriver { @{ device = 'Dev'; present = $true; version = '1.0.0'; provider = 'Acme' } }

        Restore -Device 'Dev' -Captured @{ present = $true; version = '1.2.3'; provider = 'Acme' }
        $script:checkedBackups | Should -Be @($folder)
        $script:calls[0][0] | Should -Be '/add-driver'
    }

    It 'refuses to reinstall an untrusted backup without calling pnputil' {
        $folder = Join-Path $TestDrive 'Dev\1.2.3'
        New-Item -ItemType Directory -Path $folder -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $folder 'oem1.inf') -Value ''
        Mock GetDeviceDriver { @{ device = 'Dev'; present = $true; version = '1.0.0'; provider = 'Acme' } }
        Mock Assert-TrustedBackup { throw "The driver backup '$Path' can be changed by another account, so it isn't used: test" }

        $caught = $null
        try { Restore -Device 'Dev' -Captured @{ present = $true; version = '1.2.3'; provider = 'Acme' } } catch { $caught = $_.Exception.Message }
        $caught | Should -Not -BeNullOrEmpty
        $caught.Contains($folder) | Should -BeTrue
        $caught | Should -Match 'another account'
        $script:calls | Should -BeNullOrEmpty
    }
}

Describe 'BackUpAll' {
    BeforeAll {
        function Get-BackupRoot { return $TestDrive }
        function Secure-BackupRoot { param([string] $Root) $script:events += "secure:$Root" }
        function pnputil.exe { $script:events += "pnputil:$($args[0])"; $global:LASTEXITCODE = 0 }
    }

    BeforeEach {
        $script:BackupFolder = $null
        $script:KeptBackup = $false
        $script:events = @()
    }

    It 'secures the backup root before creating the backup folder and exporting' {
        BackUpAll | Out-Null
        $script:events[0] | Should -Be "secure:$TestDrive"
        $script:events[1] | Should -Be 'pnputil:/export-driver'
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
