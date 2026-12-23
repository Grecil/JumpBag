# Drivers: backups and rollbacks through pnputil. Devices are found by the name get_devices shows,
# using pnputil's device XML (the same in every display language), which the engine's
# Get-DriverInventory provides on every Windows version. A rollback exports the installed
# package to %ProgramData%\JumpBag\driver-backups\<device>\<version> before removing it, so undo can
# reinstall exactly that package.

function Get-BackupRoot {
    return Join-Path $env:ProgramData 'JumpBag\driver-backups'
}

# Returns the folders that WatchFolder.Secure moved aside because another account could change them.
function Protect-BackupRoot {
    param([string] $Root)
    if (-not [JumpBag.Core.Insight.Elevation]::IsElevated()) { return @() }
    return @([JumpBag.Core.Watcher.WatchFolder]::Secure($Root))
}

function Secure-BackupRoot {
    param([string] $Root)
    $moved = @(Protect-BackupRoot -Root $Root)
    if ($moved.Count -gt 0) {
        throw "Another account could change the driver backups folder or the folder above it, so JumpBag moved it aside to $($moved -join ', '). The earlier driver backups are in that folder now, and undo of an earlier driver change needs them. No driver was changed."
    }
}

function Assert-TrustedBackup {
    param([string] $Path)
    $why = [JumpBag.Core.Safety.OtherWriters]::Check($Path)
    if ($why) {
        if ($why -match "is a link that can't be followed") {
            throw "The driver backup '$Path' can't be checked, so it isn't used: $why Remove the link, or point it to a folder that exists."
        }
        throw "The driver backup '$Path' can be changed by another account, so it isn't used: $why"
    }
}

function ConvertTo-SafeName {
    param([string] $Name)
    return ($Name -replace '[^A-Za-z0-9 ._-]', '_').Trim()
}

function Get-DeviceDrivers {
    param([string] $Device)

    [xml] $doc = Get-DriverInventory -Device $Device
    # The comma keeps a one-device result an array; PowerShell would otherwise hand back the XML
    # element itself, and indexing an XML element with [0] looks for a child named "0".
    return , @($doc.PnpUtil.Device | Where-Object { $_.DeviceDescription -eq $Device })
}

function Get-Packages {
    param($Node)

    # Extension packages (add-ons such as audio effects) aren't the device's driver.
    return @($Node.MatchingDrivers.DriverName | Where-Object { "$($_.Status)" -notlike '*Extension*' } | ForEach-Object {
            $parts = "$($_.DriverVersion)".Split(' ')
            # pnputil writes "02/28/2024 4.65.0.3": month first, whatever the display language.
            $date = [datetime]::MinValue
            $null = [datetime]::TryParseExact($parts[0], 'MM/dd/yyyy', [Globalization.CultureInfo]::InvariantCulture, 'None', [ref] $date)
            @{
                Inf = "$($_.DriverName)"
                Provider = "$($_.ProviderName)"
                Version = $parts[$parts.Length - 1]
                Date = $date
                # A cast, not [Convert]: it reads the same either way.
                Rank = [long] ("0x" + "$($_.Rank)")
                Installed = "$($_.Status)" -like '*Installed*'
            }
        })
}

function Test-Rollback {
    param([string] $Device, [string[]] $Classes, [switch] $NoGenericFallback)

    $nodes = Get-DeviceDrivers -Device $Device
    if ($nodes.Count -eq 0) { throw "No connected device is named '$Device'. Use the exact name get_devices shows." }

    $node = $nodes[0]
    if ($Classes -notcontains "$($node.ClassName)") {
        throw "'$Device' is a $($node.ClassName) device; this action handles $($Classes -join ', ') devices."
    }

    $inf = "$($node.DriverName)"
    if ($inf -notmatch '^oem\d+\.inf$') { throw "'$Device' uses Windows' own driver ($inf); there is nothing to roll back." }
    if (@($nodes | Where-Object { "$($_.DriverName)" -ne $inf }).Count -gt 0) { throw "Devices named '$Device' use different drivers; roll them back in Device Manager." }

    $packages = @(Get-Packages -Node $node)
    # Windows installs the best-ranked package that remains, the newest of equal ranks.
    $others = @($packages | Where-Object { $_.Inf -ne $inf } | Sort-Object { $_.Rank }, @{ Expression = { $_.Date }; Descending = $true })
    if ($others.Count -eq 0) { throw "No other driver for '$Device' is on this PC, so there is nothing to roll back to." }
    $fallback = $others[0]
    $current = @($packages | Where-Object { $_.Inf -eq $inf })[0]
    if ($current -and (Test-Newer -Package $fallback -Than $current)) {
        throw "Removing the driver '$Device' uses ($($current.Version)) would make Windows install $($fallback.Version), which is newer, not older: a newer driver is already on this PC. Device Manager (Update driver, Browse my computer, Let me pick) switches to it, or to an older one."
    }
    if ($NoGenericFallback -and $fallback.Inf -notmatch '^oem\d+\.inf$') {
        throw "Rolling back '$Device' would leave Windows' basic driver ($($fallback.Inf)), with low resolution and no acceleration. Install the previous version from the maker instead."
    }
    return $true
}

# The same maker's versions are compared as versions; otherwise the dates decide.
function Test-Newer {
    param([hashtable] $Package, [hashtable] $Than)
    $a = $Package.Version -as [version]; $b = $Than.Version -as [version]
    if ($a -and $b -and $Package.Provider -eq $Than.Provider) { return $a -gt $b }
    return $Package.Date -gt $Than.Date
}

function CanRollBack { param([string] $Device) Test-Rollback -Device $Device -Classes @('Media', 'Bluetooth', 'Camera', 'Image', 'Biometric', 'Printer') }
function CanRollBackNetwork { param([string] $Device) Test-Rollback -Device $Device -Classes @('Net') }
function CanRollBackDisplay { param([string] $Device) Test-Rollback -Device $Device -Classes @('Display') -NoGenericFallback }

function GetDeviceDriver {
    param([string] $Device)

    $nodes = Get-DeviceDrivers -Device $Device
    if ($nodes.Count -eq 0) { return @{ device = $Device; present = $false } }
    $installed = @(Get-Packages -Node $nodes[0] | Where-Object { $_.Installed })
    $version = if ($installed.Count -gt 0) { $installed[0].Version } else { '' }
    $provider = if ($installed.Count -gt 0) { $installed[0].Provider } else { '' }
    return @{ device = $Device; present = $true; version = $version; provider = $provider }
}

function RollBack {
    param([string] $Device)

    $root = Get-BackupRoot
    Secure-BackupRoot -Root $root
    $node = (Get-DeviceDrivers -Device $Device)[0]
    $inf = "$($node.DriverName)"
    $current = @(Get-Packages -Node $node | Where-Object { $_.Inf -eq $inf })[0]
    $script:RemovedVersion = $current.Version # for TestRolledBack
    $backup = Join-Path (Join-Path $root (ConvertTo-SafeName $Device)) $current.Version
    # An earlier failed export can leave the folder empty, so check for the driver, not the folder.
    if (@(Get-ChildItem -LiteralPath $backup -Filter '*.inf' -File -ErrorAction SilentlyContinue).Count -eq 0) {
        New-Item -ItemType Directory -Path $backup -Force | Out-Null
        pnputil.exe /export-driver $inf $backup | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Exporting $inf for undo failed (exit code $LASTEXITCODE), so nothing was removed." }
    }
    # Undo refuses a backup that another account can change, so don't remove the driver either.
    Assert-TrustedBackup -Path $backup

    # Removing the package from the device and the store makes Windows install the best remaining one.
    pnputil.exe /delete-driver $inf /uninstall /force | Out-Null
    if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 3010) { throw "pnputil couldn't remove $inf (exit code $LASTEXITCODE)." }
    pnputil.exe /scan-devices | Out-Null
    return @{ removed = $inf; backup = $backup }
}

function Wait-Started {
    param([string] $Device)

    for ($i = 0; $i -lt 60; $i++) {
        $nodes = Get-DeviceDrivers -Device $Device
        if ($nodes.Count -gt 0 -and "$($nodes[0].Status)" -eq 'Started') { return $nodes[0] }
        Start-Sleep -Seconds 1
    }
    return $null
}

function TestRolledBack {
    param([string] $Device)

    $node = Wait-Started -Device $Device
    if (-not $node) { throw "'$Device' didn't start again after the rollback." }
    $now = @(Get-Packages -Node $node | Where-Object { $_.Installed })[0]
    if (-not $now) { throw "The driver that '$Device' uses now couldn't be read, so the rollback isn't confirmed." }
    if ($now.Version -eq $script:RemovedVersion) { throw "'$Device' still uses $($now.Version)." }
    return $true
}

function Restore {
    param([string] $Device, [hashtable] $Captured)

    if (-not $Captured.present) { return }
    # Nothing to reinstall when the change never took effect or is already undone.
    $now = GetDeviceDriver -Device $Device
    if ($now.present -and $now.version -eq $Captured.version -and (-not $Captured.provider -or $now.provider -eq $Captured.provider)) { return }
    $backup = Join-Path (Join-Path (Get-BackupRoot) (ConvertTo-SafeName $Device)) $Captured.version
    $infs = @(Get-ChildItem -LiteralPath $backup -Filter '*.inf' -File -ErrorAction SilentlyContinue)
    if ($infs.Count -eq 0) {
        $root = Get-BackupRoot
        # WatchFolder.Secure moves aside the backups folder, or the folder above it with everything in it.
        $aside = @(Get-Item -Path "$root.not-ours-*", "$(Split-Path $root).not-ours-*\$(Split-Path $root -Leaf)" -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName })
        $where = if ($aside.Count -gt 0) { " JumpBag moved earlier backups aside because another account could change them: $($aside -join ', '). Check that folder before you copy a backup back." } else { '' }
        throw "The backup of $($Captured.version) ($backup) is missing, so it can't be reinstalled.$where"
    }
    Assert-TrustedBackup -Path $backup
    foreach ($file in $infs) {
        pnputil.exe /add-driver $file.FullName /install | Out-Null
        if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 3010 -and $LASTEXITCODE -ne 259) { throw "Reinstalling $($file.Name) failed (exit code $LASTEXITCODE)." }
    }
    pnputil.exe /scan-devices | Out-Null
    $null = Wait-Started -Device $Device
}

# ----- backup of every third-party driver -----

$script:BackupFolder = $null
$script:KeptBackup = $false

function Get-BackupFolder {
    if ($script:BackupFolder) { return $script:BackupFolder }
    return Join-Path (Get-BackupRoot) ('all-' + (Get-Date).ToString('yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture))
}

function GetBackupState {
    $folder = Get-BackupFolder
    $script:BackupFolder = $folder
    return @{ folder = $folder; existed = ($script:KeptBackup -or (Test-Path -LiteralPath $folder)) }
}

function BackUpAll {
    $folder = Get-BackupFolder
    $script:BackupFolder = $folder
    Secure-BackupRoot -Root (Get-BackupRoot)
    New-Item -ItemType Directory -Path $folder -Force | Out-Null
    pnputil.exe /export-driver * $folder | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Exporting drivers failed (exit code $LASTEXITCODE)." }
    return @{ folder = $folder }
}

function TestBackedUp {
    $folder = Get-BackupFolder
    if (@(Get-ChildItem -LiteralPath $folder -Filter '*.inf' -File -Recurse -ErrorAction SilentlyContinue).Count -gt 0) { return $true }
    # pnputil exports only drivers added to Windows (oem*.inf). A PC with none has nothing to back up,
    # and an empty backup is the right result there, not a failure.
    return @(Get-ChildItem -LiteralPath (Join-Path $env:SystemRoot 'INF') -Filter 'oem*.inf' -File -ErrorAction SilentlyContinue).Count -eq 0
}

function RemoveBackup {
    param([hashtable] $Captured)
    # Remember the saved folder so the follow-up GetBackupState check inspects that day's folder, not today's.
    if ($Captured.folder) { $script:BackupFolder = $Captured.folder }
    # A folder that was there before isn't ours to remove, so it doesn't matter if a person deleted it since.
    $script:KeptBackup = [bool]$Captured.existed
    if (-not $Captured.existed -and $Captured.folder -and (Test-Path -LiteralPath $Captured.folder)) {
        Remove-Item -LiteralPath $Captured.folder -Recurse -Force
    }
}
