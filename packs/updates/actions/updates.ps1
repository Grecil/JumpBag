# Windows Update restart settings, stored where Settings > Windows Update keeps them
# (HKLM\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings). Captures save the values by name; restore writes
# them back, or removes the ones that didn't exist.

$ActiveHoursNames = @('ActiveHoursStart', 'ActiveHoursEnd', 'SmartActiveHoursState')
$PauseNames = @('PauseUpdatesStartTime', 'PauseUpdatesExpiryTime', 'PauseFeatureUpdatesStartTime', 'PauseFeatureUpdatesEndTime', 'PauseQualityUpdatesStartTime', 'PauseQualityUpdatesEndTime')
$MaxActiveHours = 18
$MaxPauseWeeks = 5

function Get-UxValues {
    param([string[]] $Names)
    $values = @{}
    $item = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings' -ErrorAction SilentlyContinue
    foreach ($name in $Names) {
        $values[$name] = if ($null -ne $item) { $item.$name } else { $null }
    }
    return $values
}

function Restore-UxValues {
    param([string[]] $Names, $Captured)
    foreach ($name in $Names) {
        $value = $Captured.$name
        if ($null -eq $value) {
            Remove-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings' -Name $name -ErrorAction SilentlyContinue
        }
        elseif ("$value" -match '^[0-9]+$') {
            Set-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings' -Name $name -Type DWord -Value ([int]::Parse("$value", [Globalization.CultureInfo]::InvariantCulture))
        }
        else {
            Set-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings' -Name $name -Type String -Value "$value"
        }
    }
}

# Active hours: Windows doesn't restart for updates between start and end (up to 18 hours, may wrap past midnight).

function Get-ActiveSpan {
    param([int] $Start, [int] $End)
    if ($Start -lt 0 -or $Start -gt 23 -or $End -lt 0 -or $End -gt 23) { throw 'Hours are 0 to 23 (0 is midnight, 13 is 1 PM).' }
    if ($Start -eq $End) { throw 'Start and end must differ.' }
    return ($End - $Start + 24) % 24
}

function CanSetActiveHours {
    param([int] $Start, [int] $End)
    $span = Get-ActiveSpan -Start $Start -End $End
    if ($span -gt $MaxActiveHours) { throw "Active hours can cover at most $MaxActiveHours hours; $Start to $End is $span." }
    return $true
}

function GetActiveHours { return Get-UxValues -Names $ActiveHoursNames }

function SetActiveHours {
    param([int] $Start, [int] $End)
    Set-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings' -Name 'ActiveHoursStart' -Type DWord -Value $Start
    Set-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings' -Name 'ActiveHoursEnd' -Type DWord -Value $End
    # Manual hours replace "Adjust active hours automatically", as in Settings.
    Set-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings' -Name 'SmartActiveHoursState' -Type DWord -Value 0
}

function TestActiveHours {
    param([int] $Start, [int] $End)
    $now = Get-UxValues -Names $ActiveHoursNames
    if ("$($now.ActiveHoursStart)" -ne "$Start" -or "$($now.ActiveHoursEnd)" -ne "$End") { throw "Active hours read back as $($now.ActiveHoursStart) to $($now.ActiveHoursEnd)." }
    return $true
}

function RestoreActiveHours {
    param($Captured)
    Restore-UxValues -Names $ActiveHoursNames -Captured $Captured
}

# Pausing: the same values Settings writes for "Pause updates" (UTC times).

function Format-UtcTime {
    param([datetime] $Time)
    return $Time.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ', [Globalization.CultureInfo]::InvariantCulture)
}

function CanPause {
    param([int] $Weeks)
    if ($Weeks -lt 1 -or $Weeks -gt $MaxPauseWeeks) { throw "Windows pauses updates for 1 to $MaxPauseWeeks weeks." }
    return $true
}

function GetPause { return Get-UxValues -Names $PauseNames }

function PauseUpdates {
    param([int] $Weeks)
    $start = Format-UtcTime -Time (Get-Date)
    $end = Format-UtcTime -Time ((Get-Date).AddDays(7 * $Weeks))
    Set-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings' -Name 'PauseUpdatesStartTime' -Type String -Value $start
    Set-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings' -Name 'PauseUpdatesExpiryTime' -Type String -Value $end
    Set-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings' -Name 'PauseFeatureUpdatesStartTime' -Type String -Value $start
    Set-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings' -Name 'PauseFeatureUpdatesEndTime' -Type String -Value $end
    Set-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings' -Name 'PauseQualityUpdatesStartTime' -Type String -Value $start
    Set-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings' -Name 'PauseQualityUpdatesEndTime' -Type String -Value $end
    return @{ pausedUntil = $end }
}

function TestPaused {
    $now = Get-UxValues -Names $PauseNames
    $until = "$($now.PauseUpdatesExpiryTime)"
    $parsed = [datetime]::MinValue
    $styles = [Globalization.DateTimeStyles]::AssumeUniversal -bor [Globalization.DateTimeStyles]::AdjustToUniversal
    $valid = [datetime]::TryParseExact($until, 'yyyy-MM-ddTHH:mm:ssZ', [Globalization.CultureInfo]::InvariantCulture, $styles, [ref] $parsed)
    $nowUtc = (Get-Date).ToUniversalTime()
    # Reject dates far in the future too, such as a Thai Buddhist year (2569) saved as if it were Gregorian.
    if (-not $valid -or $parsed -le $nowUtc -or $parsed -gt $nowUtc.AddYears(1)) { throw "Updates aren't paused (expiry '$until')." }
    return $true
}

function RestorePause {
    param($Captured)
    Restore-UxValues -Names $PauseNames -Captured $Captured
}
