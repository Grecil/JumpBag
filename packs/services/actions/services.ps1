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

function SetStartType {
    param([string] $Name, [string] $Start_Type)
    Set-Service -Name $Name -StartupType (ConvertTo-StartupType -StartType $Start_Type)
}

function RestoreStartType {
    param([string] $Name, [hashtable] $Captured)

    if (-not $Captured.exists) { return }
    $previous = switch ($Captured.startMode) {
        'Auto' { if ($Captured.delayedAutoStart) { 'AutomaticDelayed' } else { 'Automatic' } }
        'Manual' { 'Manual' }
        'Disabled' { 'Disabled' }
        default { throw "Can't restore start mode '$($Captured.startMode)'." }
    }
    Set-Service -Name $Name -StartupType (ConvertTo-StartupType -StartType $previous)
}
