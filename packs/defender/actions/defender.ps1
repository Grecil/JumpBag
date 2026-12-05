# Microsoft Defender folder exclusions. Reading them needs administrator rights, as changing them does.

function Get-Exclusions {
    $paths = @((Get-MpPreference).ExclusionPath | Where-Object { $_ })
    if ($paths | Where-Object { $_ -like 'N/A*' }) { throw 'Defender exclusions can only be read with administrator rights.' }
    return $paths
}

function Find-Exclusion {
    param([string] $Path)
    $wanted = $Path.TrimEnd('\')
    return Get-Exclusions | Where-Object { $_.TrimEnd('\') -ieq $wanted } | Select-Object -First 1
}

function CanExclude {
    param([string] $Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { throw "$Path isn't a folder." }
    $null = Get-Exclusions # Defender is there, and its exclusions can be read
    return $true
}

function CanRemove {
    param([string] $Path)
    if (-not (Find-Exclusion -Path $Path)) { throw "$Path isn't excluded from Microsoft Defender, so there's nothing to remove." }
    return $true
}

function GetExclusion {
    param([string] $Path)
    $full = if (Test-Path -LiteralPath $Path) { (Resolve-Path -LiteralPath $Path).Path } else { $Path }
    $existing = Find-Exclusion -Path $full
    return @{ path = $full; excluded = [bool] $existing; as = "$existing" }
}

function AddExclusion {
    param([string] $Path)
    $full = (Resolve-Path -LiteralPath $Path).Path
    Add-MpPreference -ExclusionPath $full
}

function RemoveExclusion {
    param([string] $Path)
    $existing = Find-Exclusion -Path $Path
    if (-not $existing) { throw "$Path isn't excluded." }
    Remove-MpPreference -ExclusionPath $existing
}

function TestExcluded {
    param([string] $Path)
    if (-not (Find-Exclusion -Path (Resolve-Path -LiteralPath $Path).Path)) { throw "$Path isn't excluded." }
    return $true
}

function TestNotExcluded {
    param([string] $Path)
    if (Find-Exclusion -Path $Path) { throw "$Path is still excluded." }
    return $true
}

function RestoreExclusion {
    param($Captured)
    $now = Find-Exclusion -Path $Captured.path
    if ($Captured.excluded -and -not $now) { Add-MpPreference -ExclusionPath $Captured.as }
    elseif (-not $Captured.excluded -and $now) { Remove-MpPreference -ExclusionPath $now }
}

# ---- real-time protection off for a while ---------------------------------------------------------------------
# A one-off SYSTEM task turns it back on at the time, or at the next start if the PC was off or asleep then.

$RealtimeTaskPath = '\JumpBag\'
$RealtimeTaskName = 'Defender real-time protection back on'

function Get-RealtimeTask {
    return Get-ScheduledTask -TaskPath $RealtimeTaskPath -TaskName $RealtimeTaskName -ErrorAction SilentlyContinue
}

function CanPauseRealtime {
    param([int] $Minutes)
    if ($Minutes -lt 1) { throw 'Give at least 1 minute.' }
    $status = Get-MpComputerStatus -ErrorAction Stop
    if ($status.AMRunningMode -and $status.AMRunningMode -ne 'Normal') {
        throw "Microsoft Defender isn't the active antivirus here (it's in $($status.AMRunningMode) mode): there's no real-time protection of its own to turn off."
    }
    # A pause still running is the likeliest reason it's off, so say that first.
    if (Get-RealtimeTask) { throw 'An earlier pause is still running, with its timed re-enable waiting: undo that one first.' }
    if (-not $status.RealTimeProtectionEnabled) { throw 'Real-time protection is already off.' }
    if ($status.IsTamperProtected) {
        throw 'Tamper Protection is on, and it stops anything but Windows Security turning real-time protection off. Turn it off in Windows Security > Virus & threat protection > Manage settings, run this again, and turn Tamper Protection back on afterwards.'
    }
    return $true
}

function GetRealtime {
    return @{ disabled = [bool] (Get-MpPreference).DisableRealtimeMonitoring }
}

function PauseRealtime {
    param([int] $Minutes)
    # The task is in place before protection goes off, so a failure in between never leaves it off for good.
    $command = "`$ErrorActionPreference = 'Stop'; Set-MpPreference -DisableRealtimeMonitoring `$false -ErrorAction Stop; Unregister-ScheduledTask -TaskPath '$RealtimeTaskPath' -TaskName '$RealtimeTaskName' -Confirm:`$false"
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -NonInteractive -Command `"$command`""
    $triggers = @(
        (New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes($Minutes)),
        (New-ScheduledTaskTrigger -AtStartup)
    )
    $principal = New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    Register-ScheduledTask -TaskPath $RealtimeTaskPath -TaskName $RealtimeTaskName -Action $action -Trigger $triggers -Principal $principal -Settings $settings -Force | Out-Null
    Set-MpPreference -DisableRealtimeMonitoring $true
}

function TestRealtimePaused {
    if (-not (Get-MpPreference).DisableRealtimeMonitoring) { throw "Real-time protection didn't turn off (Tamper Protection or a policy may have stopped it)." }
    if (-not (Get-RealtimeTask)) { throw "The task that turns it back on isn't there." }
    return $true
}

function RestoreRealtime {
    param($Captured)
    if (-not $Captured.disabled) { Set-MpPreference -DisableRealtimeMonitoring $false }
    if (Get-RealtimeTask) { Unregister-ScheduledTask -TaskPath $RealtimeTaskPath -TaskName $RealtimeTaskName -Confirm:$false }
}
