# Power: hibernation and power plans, through powercfg.

# ----- hibernation -----

function Get-HibernationEnabled {
    $value = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Power' -Name HibernateEnabled -ErrorAction SilentlyContinue
    if ($null -eq $value) { return $true } # Windows' default when the value is absent
    return $value.HibernateEnabled -eq 1
}

function HibernationState { return @{ enabled = (Get-HibernationEnabled) } }
function HibernationIsOn { return (Get-HibernationEnabled) }
function HibernationIsOff { return -not (Get-HibernationEnabled) }

function Set-Hibernation {
    param([bool] $On)
    $state = if ($On) { 'on' } else { 'off' }
    powercfg /hibernate $state
    if ($LASTEXITCODE -ne 0) { throw "powercfg /hibernate $state failed (exit code $LASTEXITCODE)." }
}

function EnableHibernation { Set-Hibernation -On $true }
function DisableHibernation { Set-Hibernation -On $false }
function RestoreHibernation {
    param([hashtable] $Captured)
    # Nothing to put back when turning it on or off failed: powercfg would fail again, and stop every later change.
    if ((Get-HibernationEnabled) -ne [bool]$Captured.enabled) { Set-Hibernation -On ([bool]$Captured.enabled) }
}

# ----- power plans -----

function Get-PlanGuid {
    param([string] $Plan)
    switch ($Plan) {
        'balanced' { return '381b4222-f694-41f0-9685-ff5bb260df2e' }
        'high-performance' { return '8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c' }
        'power-saver' { return 'a1841308-3541-4fab-bc81-f71556f20b4a' }
        default { throw "Unknown plan '$Plan'." }
    }
}

function Get-GuidFromText {
    param([string] $Text)
    if ($Text -match '([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})') { return $Matches[1].ToLowerInvariant() }
    throw "No power plan GUID found in: $Text"
}

function Get-ActivePlanGuid { return Get-GuidFromText -Text ((powercfg /getactivescheme) -join ' ') }

function ActivePlan { return @{ guid = (Get-ActivePlanGuid) } }

function PlanExists {
    param([string] $Plan)
    $guid = Get-PlanGuid -Plan $Plan
    if (((powercfg /list) -join ' ') -notmatch $guid) {
        throw "This PC doesn't offer the $Plan plan. Many modern laptops only have Balanced, with power modes in Settings, System, Power."
    }
    return $true
}

function Set-ActivePlan {
    param([string] $Guid)
    powercfg /setactive $Guid
    if ($LASTEXITCODE -ne 0) { throw "powercfg /setactive $Guid failed (exit code $LASTEXITCODE)." }
}

function SetPlan { param([string] $Plan) Set-ActivePlan -Guid (Get-PlanGuid -Plan $Plan) }
function PlanIsActive { param([string] $Plan) return (Get-ActivePlanGuid) -eq (Get-PlanGuid -Plan $Plan) }
function RestorePlan { param([hashtable] $Captured) Set-ActivePlan -Guid $Captured.guid }
