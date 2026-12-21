# Boot configuration. Changes to the boot entry go through Start-BootTrial: tried once on a copy, kept only if
# Windows starts with it (see the pack's description). The boot menu timeout is changed directly.

# ---- the boot entry, tried once -----------------------------------------------------------------------------

function Get-EntryState {
    param([string[]] $Names)
    $now = Get-BootSetting -Names $Names
    return @{ original = $now.entry; previous = $now.values }
}

function Assert-Armed {
    param([string] $Name, [string] $Value)
    $now = Get-BootSetting -Names @($Name)
    if (-not $now.trialPending) { throw 'No boot trial is waiting for the restart.' }
    if ("$($now.trialSettings[$Name])" -ne $Value) { throw "The trial entry has $Name = '$($now.trialSettings[$Name])', not '$Value'." }
    return $true
}

function NoTrialPending {
    $now = Get-BootSetting -Names @()
    if ($now.trialPending) { throw 'Another boot change is waiting for its trial restart: restart first (jumpbag boot status), or undo that change.' }
    if ($now.trialCopyLeft) { throw 'The copy from the last kept boot change is still being cleaned up: restart once more before making another boot change.' }
    return $true
}

function RestoreBootEntry {
    param($Captured)
    $previous = @{}
    foreach ($key in $Captured.previous.Keys) { $previous[$key] = $Captured.previous[$key] }
    Undo-BootChange -Original $Captured.original -Previous $previous
}

function GetHypervisor { return Get-EntryState -Names @('hypervisorlaunchtype') }

function SetHypervisor {
    param([string] $State)
    $value = if ($State -eq 'off') { 'Off' } else { 'Auto' }
    return Start-BootTrial -Settings @{ hypervisorlaunchtype = $value } -Description "hypervisor $State"
}

function TestHypervisorArmed {
    param([string] $State)
    return Assert-Armed -Name 'hypervisorlaunchtype' -Value $(if ($State -eq 'off') { 'Off' } else { 'Auto' })
}

# For recipes: the setting the entry will have. A trial waiting for its restart that sets it decides (apply doesn't
# arm a second one); otherwise the entry Windows starts. An entry without the value starts without the hypervisor and
# without test signing.
function Test-EntryHas {
    param([string] $Name, [string] $Value, [string] $Absent)
    $now = Get-BootSetting -Names @($Name)
    if ($now.trialPending -and $null -ne $now.trialSettings -and $now.trialSettings.ContainsKey($Name)) {
        $trial = "$($now.trialSettings[$Name])"
        if ($trial -ne $Value) { throw "A boot change waiting for its trial restart sets $Name = '$trial', not '$Value'." }
        return $true
    }
    $current = $now.values[$Name]
    if ($null -eq $current -or "$current" -eq '') { $current = $Absent }
    if ("$current" -ne $Value) { throw "The boot entry has $Name = '$current', not '$Value'." }
    return $true
}

function TestHypervisorIs {
    param([string] $State)
    return Test-EntryHas -Name 'hypervisorlaunchtype' -Value $(if ($State -eq 'off') { 'Off' } else { 'Auto' }) -Absent 'Off'
}

function TestTestSigningIs {
    param([string] $State)
    return Test-EntryHas -Name 'testsigning' -Value $(if ($State -eq 'on') { 'Yes' } else { 'No' }) -Absent 'No'
}

function CanSetTestSigning {
    param([string] $State)
    $null = NoTrialPending
    if ($State -eq 'on') {
        $secure = $false
        try { $secure = Confirm-SecureBootUEFI } catch { $secure = $false } # legacy BIOS, or not readable: let bcdedit decide
        if ($secure) { throw 'Secure Boot is on, and it doesn''t allow test signing: turn Secure Boot off in the firmware settings first.' }
    }
    return $true
}

function GetTestSigning { return Get-EntryState -Names @('testsigning') }

function SetTestSigning {
    param([string] $State)
    $value = if ($State -eq 'on') { 'Yes' } else { 'No' }
    return Start-BootTrial -Settings @{ testsigning = $value } -Description "test signing $State"
}

function TestTestSigningArmed {
    param([string] $State)
    return Assert-Armed -Name 'testsigning' -Value $(if ($State -eq 'on') { 'Yes' } else { 'No' })
}

# ---- the boot menu ------------------------------------------------------------------------------------------

# The boot manager's default entry is its element 23000003; each entry's name is 12000004 and its kind is
# Description\Type (0x10200003 is a Windows boot loader). Read from the hive, the same in every language.
# The paths are parameters that default to the real hive, so tests pass a throwaway one and can never reach it.
$BcdObjects = 'HKLM:\BCD00000000\Objects'
$BootManagerId = '{9dea862c-5cdd-4e70-acc1-f32b344d4795}'

function Get-BootEntries {
    param([string] $Objects = $BcdObjects)
    Get-ChildItem -LiteralPath $Objects | ForEach-Object {
        $type = (Get-ItemProperty -LiteralPath "$($_.PSPath)\Description" -Name Type -ErrorAction SilentlyContinue).Type
        if ($type -eq 0x10200003) {
            $name = (Get-ItemProperty -LiteralPath "$($_.PSPath)\Elements\12000004" -Name Element -ErrorAction SilentlyContinue).Element
            [pscustomobject] @{ Id = $_.PSChildName; Name = "$name".Trim() }
        }
    }
}

function Get-DefaultEntry {
    param([string] $Objects = $BcdObjects)
    return "$((Get-ItemProperty -LiteralPath "$Objects\$BootManagerId\Elements\23000003" -Name Element -ErrorAction SilentlyContinue).Element)"
}

function CanSetDefault {
    param([string] $Entry, [string] $Objects = $BcdObjects)
    $null = NoTrialPending # a trial's copy is deleted after its restart: never make it, or anything, the default meanwhile
    $entries = @(Get-BootEntries -Objects $Objects | Where-Object { $_.Name -notlike '*(JumpBag trial:*' })
    if (-not ($entries | Where-Object { $_.Id -ieq $Entry })) {
        $list = ($entries | ForEach-Object { "$($_.Id) ($($_.Name))" }) -join '; '
        throw "$Entry isn't a Windows entry in the boot menu. The entries are: $list."
    }
    return $true
}

function GetDefault {
    param([string] $Objects = $BcdObjects)
    return @{ entry = Get-DefaultEntry -Objects $Objects }
}

function SetDefault {
    param([string] $Entry)
    bcdedit /default $Entry | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "bcdedit /default failed (exit $LASTEXITCODE)." }
}

function TestDefault {
    param([string] $Entry, [string] $Objects = $BcdObjects)
    $now = Get-DefaultEntry -Objects $Objects
    if ($now -ine $Entry) { throw "The default entry is $now, not $Entry." }
    return $true
}

function RestoreDefault {
    param($Captured)
    if ($Captured.entry) {
        bcdedit /default $Captured.entry | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "bcdedit /default failed (exit $LASTEXITCODE)." }
    }
}

# Read from the BCD hive (the boot manager's element 25000004), not bcdedit's listing, whose names are in Windows'
# display language. Null when no timeout is set.
$TimeoutElement = 'HKLM:\BCD00000000\Objects\{9dea862c-5cdd-4e70-acc1-f32b344d4795}\Elements\25000004'

function Get-MenuTimeout {
    $item = Get-ItemProperty -LiteralPath $TimeoutElement -Name Element -ErrorAction SilentlyContinue
    if ($null -eq $item) { return $null }
    $bytes = [byte[]] $item.Element
    return [int] [BitConverter]::ToUInt64(($bytes + (,0 * 8))[0..7], 0)
}

function GetTimeout { return @{ seconds = Get-MenuTimeout } }

function SetTimeout {
    param([int] $Seconds)
    bcdedit /timeout $Seconds | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "bcdedit /timeout failed (exit $LASTEXITCODE)." }
}

function TestTimeout {
    param([int] $Seconds)
    $now = Get-MenuTimeout
    if ($now -ne $Seconds) { throw "The boot menu waits $now seconds, not $Seconds." }
    return $true
}

function RestoreTimeout {
    param($Captured)
    if ($null -ne $Captured.seconds) {
        bcdedit /timeout $Captured.seconds | Out-Null
    }
    else {
        bcdedit /deletevalue '{bootmgr}' timeout | Out-Null # there was none before
    }
    if ($LASTEXITCODE -ne 0) { throw "bcdedit failed to put the timeout back (exit $LASTEXITCODE)." }
}
