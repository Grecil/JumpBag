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
