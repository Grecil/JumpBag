# Time zone and clock sync.

function Test-AutomaticTimeZone {
    $service = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\tzautoupdate' -Name 'Start' -ErrorAction SilentlyContinue
    return $null -ne $service -and $service.Start -eq 3
}

function CanSetZone {
    param([string] $Id)
    $zone = Get-TimeZone -ListAvailable | Where-Object { $_.Id -eq $Id.Trim() }
    if ($null -eq $zone) { throw "'$Id' isn't a Windows time zone id. Ids look like 'Pacific Standard Time' or 'India Standard Time'; Get-TimeZone -ListAvailable lists them." }
    if (Test-AutomaticTimeZone) { throw 'Set time zone automatically is on and would change it back. Run time.auto-zone.disable first.' }
    return $true
}

function GetZone { return @{ id = "$((Get-TimeZone).Id)" } }

function SetZone {
    param([string] $Id)
    Set-TimeZone -Id $Id.Trim()
}

function TestZone {
    param([string] $Id)
    $now = "$((Get-TimeZone).Id)"
    if ($now -ne $Id.Trim()) { throw "The time zone is still $now." }
    return $true
}

function RestoreZone {
    param($Captured)
    Set-TimeZone -Id "$($Captured.id)"
}

# Clock sync: Windows Time asks its time server (time.windows.com unless changed) for the time now.

function CanSync {
    $parameters = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\W32Time\Parameters' -ErrorAction SilentlyContinue
    if ($null -eq $parameters -or $parameters.Type -eq 'NoSync') { throw 'Set time automatically is off. Turn it on in Settings > Time & language > Date & time; that also syncs the clock.' }
    $service = Get-Service -Name 'W32Time' -ErrorAction SilentlyContinue
    if ($null -eq $service) { throw 'The Windows Time service is missing.' }
    if ("$($service.StartType)" -eq 'Disabled') { throw 'The Windows Time service is disabled, so the clock is never synced. Set it to Manual (services.start-type.set name=W32Time) first.' }
    return $true
}

function SyncNow {
    if ("$((Get-Service -Name 'W32Time').Status)" -ne 'Running') { Start-Service -Name 'W32Time' }
    $output = (& w32tm.exe /resync /force 2>&1 | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) { throw "The clock couldn't be synced: $output" }
    return @{ result = $output }
}

function TestSynced {
    $source = (& w32tm.exe /query /source 2>&1 | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or $source -match 'Local CMOS Clock|Free-running System Clock') { throw "Windows Time has no time server answering (source: $source)." }
    return $true
}
