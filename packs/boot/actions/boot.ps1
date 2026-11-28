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
