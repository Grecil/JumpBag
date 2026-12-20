# Services: change a service's start type and put it back.
# Start types: Automatic, AutomaticDelayed, Manual, Disabled. A change takes effect at the
# next boot; the service's current running state is left alone.

function ConvertTo-StartupType {
    param([string] $StartType)

    switch ($StartType) {
        'Automatic' { return 'Automatic' }
        'AutomaticDelayed' { return 'AutomaticDelayedStart' }
        'Manual' { return 'Manual' }
        'Disabled' { return 'Disabled' }
        default { throw "Unsupported start type '$StartType'." }
    }
}

function Set-ServiceStartType {
    param([string] $Name, [string] $StartType)

    # sc.exe handles delayed-auto in both Windows PowerShell 5.1 (where Set-Service lacks it) and PowerShell 7,
    # and start= auto also clears DelayedAutoStart.
    if ($StartType -eq 'AutomaticDelayed' -or $StartType -eq 'Automatic') {
        $scMode = if ($StartType -eq 'AutomaticDelayed') { 'delayed-auto' } else { 'auto' }
        $output = (& sc.exe config $Name start= $scMode 2>&1 | Out-String).Trim()
        if ($LASTEXITCODE -ne 0) { throw "sc.exe config $Name start= $scMode failed (exit code $LASTEXITCODE): $output" }
        return
    }
    Set-Service -Name $Name -StartupType (ConvertTo-StartupType -StartType $StartType)
}

function SetStartType {
    param([string] $Name, [string] $Start_Type)
    Set-ServiceStartType -Name $Name -StartType $Start_Type
}

function RestoreStartType {
    param([string] $Name, [hashtable] $Captured)

    if (-not $Captured.exists) { return }
    $escaped = $Name.Replace('\', '\\').Replace("'", "\'")
    $current = Get-CimInstance -ClassName Win32_Service -Filter "Name = '$escaped'" -ErrorAction SilentlyContinue
    if ($current -and "$($current.StartMode)" -eq "$($Captured.startMode)" -and ([bool]$current.DelayedAutoStart -eq [bool]$Captured.delayedAutoStart)) {
        return
    }
    $previous = switch ($Captured.startMode) {
        'Auto' { if ($Captured.delayedAutoStart) { 'AutomaticDelayed' } else { 'Automatic' } }
        'Manual' { 'Manual' }
        'Disabled' { 'Disabled' }
        default { throw "Can't restore start mode '$($Captured.startMode)'." }
    }
    Set-ServiceStartType -Name $Name -StartType $previous
}
