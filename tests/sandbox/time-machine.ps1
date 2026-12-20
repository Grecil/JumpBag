<#
.SYNOPSIS
    The time machine's acceptance test, run inside Windows Sandbox by Invoke-RoundTrips.ps1 -TimeMachine, or in a
    disposable VM, where Defender, the boot store and Windows features are there too.

.DESCRIPTION
    Takes a checkpoint, then changes 51 things the way a debloat script does, with plain PowerShell and
    Windows' own tools, never through JumpBag: registry tweaks and policies, services, scheduled tasks (turned off,
    deleted and added), the hosts file, .wslconfig, a startup file, environment variables, a power setting, a
    firewall rule, a Defender exclusion, a Windows feature and the boot menu timeout. Then:

    1. jumpbag diff must list every one of them;
    2. jumpbag rollback --yes must put every one back, checked with each tweak's own reading of the state;
    3. jumpbag diff afterwards must find nothing left to put back.

    A tweak that can't be made in this Sandbox (a service or task it doesn't have) is reported as not applicable.
    Never run this on a real PC: it changes the machine it runs on.
#>
param(
    [Parameter(Mandatory)] [string] $Exe,
    [string] $Dll,
    [Parameter(Mandatory)] [string] $Results,
    # Run in a throwaway VM instead of Windows Sandbox.
    [switch] $IAmInADisposableVm
)

$ErrorActionPreference = 'Stop'
if ($env:USERNAME -ne 'WDAGUtilityAccount' -and -not $IAmInADisposableVm) {
    throw 'This test changes the PC it runs on: run it in Windows Sandbox, or in a disposable VM with -IAmInADisposableVm.'
}

# The mapped folder belongs to the host's account, which is another account in here: an elevated rollback rightly
# refuses to run from it. So JumpBag runs from a copy in Program Files, which only administrators can change.
$program = if ($Dll) { Split-Path $Dll -Parent } else { Split-Path $Exe -Parent }
$local = Join-Path $env:ProgramFiles 'JumpBagTest\cli'
New-Item -ItemType Directory -Force -Path $local | Out-Null
Copy-Item -Path (Join-Path $program '*') -Destination $local -Recurse -Force
if ($Dll) { $Dll = Join-Path $local (Split-Path $Dll -Leaf) } else { $Exe = Join-Path $local (Split-Path $Exe -Leaf) }

# Output is stdout only, so --json parses; stderr (a release outside the install folder notes that setup hasn't run)
# goes to the log. Windows PowerShell turns a redirected stderr line into an error, which 'Stop' would throw.
function JumpBag([string[]] $Arguments) {
    $ErrorActionPreference = 'Continue'
    $all = if ($Dll) { @($Dll) + $Arguments } else { $Arguments }
    $errors = [IO.Path]::GetTempFileName()
    $output = & $Exe @all 2>$errors | Out-String
    $code = $LASTEXITCODE
    $stderr = Get-Content -LiteralPath $errors -Raw
    Remove-Item -LiteralPath $errors
    [pscustomobject]@{ Code = $code; Output = $(if ($stderr) { $output + "`n[stderr] " + $stderr.Trim() } else { $output }); Stdout = $output }
}

function RegValue([string] $Path, [string] $Name) {
    $item = Get-ItemProperty -LiteralPath $Path -Name $Name -ErrorAction SilentlyContinue
    if ($null -eq $item) { return '<absent>' }
    "$($item.$Name)"
}

function SetReg([string] $Path, [string] $Name, $Value, [string] $Type = 'DWord') {
    if (-not (Test-Path -LiteralPath $Path)) { New-Item -Path $Path -Force | Out-Null }
    New-ItemProperty -LiteralPath $Path -Name $Name -Value $Value -PropertyType $Type -Force | Out-Null
}

function TaskState([string] $Path) {
    $folder = Split-Path $Path -Parent
    $name = Split-Path $Path -Leaf
    $task = Get-ScheduledTask -TaskPath ($folder.TrimEnd('\') + '\') -TaskName $name -ErrorAction SilentlyContinue
    if ($null -eq $task) { return '<absent>' }
    "$($task.State)"
}

function FileState([string] $Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return '<absent>' }
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

$hosts = "$env:windir\System32\drivers\etc\hosts"
$wslconfig = "$env:USERPROFILE\.wslconfig"
$startupFile = Join-Path ([Environment]::GetFolderPath('Startup')) 'jumpbag-tweak.cmd'
$adv = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced'
$cdm = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager'
$sessionEnv = 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Environment'
$videoIdle = '3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e'
$subVideo = '7516b95f-f776-4464-8c53-06167f40cc99'
function RawValue([string] $Path, [string] $Name) { "$((Get-Item -LiteralPath $Path).GetValue($Name, '<absent>', 'DoNotExpandEnvironmentNames'))" }

function MonitorTimeout { ((powercfg /q SCHEME_CURRENT SUB_VIDEO VIDEOIDLE) | Select-String 'AC Power Setting Index' | Select-Object -First 1).ToString().Trim() }

# A key the debloat deletes: made before the checkpoint, inside a saved root.
SetReg 'HKCU:\Control Panel\JumpBagPrecreated' 'Kept' 1
SetReg 'HKCU:\Control Panel\JumpBagPrecreated\Child' 'Text' 'hello' 'String'

$tweaks = @(
    # Registry, this user
    @{ Name = 'HideFileExt'; Match = 'Explorer\\Advanced\\HideFileExt'; Check = { RegValue $adv HideFileExt }; Apply = { SetReg $adv HideFileExt 0 } }
    @{ Name = 'Hidden'; Match = 'Explorer\\Advanced\\Hidden'; Check = { RegValue $adv Hidden }; Apply = { SetReg $adv Hidden 1 } }
    @{ Name = 'TaskbarAl'; Match = 'Explorer\\Advanced\\TaskbarAl'; Check = { RegValue $adv TaskbarAl }; Apply = { SetReg $adv TaskbarAl 0 } }
    @{ Name = 'ShowTaskViewButton'; Match = 'Explorer\\Advanced\\ShowTaskViewButton'; Check = { RegValue $adv ShowTaskViewButton }; Apply = { SetReg $adv ShowTaskViewButton 0 } }
    @{ Name = 'LaunchTo'; Match = 'Explorer\\Advanced\\LaunchTo'; Check = { RegValue $adv LaunchTo }; Apply = { SetReg $adv LaunchTo 1 } }
    @{ Name = 'SearchboxTaskbarMode'; Match = 'CurrentVersion\\Search\\SearchboxTaskbarMode'; Check = { RegValue 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Search' SearchboxTaskbarMode }; Apply = { SetReg 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Search' SearchboxTaskbarMode 0 } }
    @{ Name = 'Advertising ID'; Match = 'AdvertisingInfo\\Enabled'; Check = { RegValue 'HKCU:\Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo' Enabled }; Apply = { SetReg 'HKCU:\Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo' Enabled 0 } }
    @{ Name = 'Start suggestions'; Match = 'ContentDeliveryManager\\SubscribedContent-338388Enabled'; Check = { RegValue $cdm 'SubscribedContent-338388Enabled' }; Apply = { SetReg $cdm 'SubscribedContent-338388Enabled' 0 } }
    @{ Name = 'Pane suggestions'; Match = 'ContentDeliveryManager\\SystemPaneSuggestionsEnabled'; Check = { RegValue $cdm SystemPaneSuggestionsEnabled }; Apply = { SetReg $cdm SystemPaneSuggestionsEnabled 0 } }
    @{ Name = 'Tailored experiences'; Match = 'Privacy\\TailoredExperiencesWithDiagnosticDataEnabled'; Check = { RegValue 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Privacy' TailoredExperiencesWithDiagnosticDataEnabled }; Apply = { SetReg 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Privacy' TailoredExperiencesWithDiagnosticDataEnabled 0 } }
    @{ Name = 'Feedback frequency'; Match = 'Microsoft\\Siuf'; Check = { RegValue 'HKCU:\Software\Microsoft\Siuf\Rules' NumberOfSIUFInPeriod }; Apply = { SetReg 'HKCU:\Software\Microsoft\Siuf\Rules' NumberOfSIUFInPeriod 0 } }
    @{ Name = 'Menu delay'; Match = 'Control Panel\\Desktop\\MenuShowDelay'; Check = { RegValue 'HKCU:\Control Panel\Desktop' MenuShowDelay }; Apply = { SetReg 'HKCU:\Control Panel\Desktop' MenuShowDelay '0' 'String' } }
    @{ Name = 'Mouse acceleration'; Match = 'Control Panel\\Mouse\\MouseSpeed'; Check = { RegValue 'HKCU:\Control Panel\Mouse' MouseSpeed }; Apply = { SetReg 'HKCU:\Control Panel\Mouse' MouseSpeed '0' 'String' } }
    @{ Name = 'Sticky keys'; Match = 'StickyKeys\\Flags'; Check = { RegValue 'HKCU:\Control Panel\Accessibility\StickyKeys' Flags }; Apply = { SetReg 'HKCU:\Control Panel\Accessibility\StickyKeys' Flags '506' 'String' } }
    @{ Name = 'Game DVR'; Match = 'GameConfigStore\\GameDVR_Enabled'; Check = { RegValue 'HKCU:\System\GameConfigStore' GameDVR_Enabled }; Apply = { SetReg 'HKCU:\System\GameConfigStore' GameDVR_Enabled 0 } }
    @{ Name = 'Classic context menu'; Match = '86ca1aa0-34aa-4e8b-a509-50c905bae2a2'; Check = { Test-Path 'HKCU:\Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}' }; Apply = { New-Item -Path 'HKCU:\Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32' -Value '' -Force | Out-Null } }
    @{ Name = 'Deleted key'; Match = 'Control Panel\\JumpBagPrecreated'; Check = { "$(RegValue 'HKCU:\Control Panel\JumpBagPrecreated' Kept)/$(RegValue 'HKCU:\Control Panel\JumpBagPrecreated\Child' Text)" }; Apply = { Remove-Item 'HKCU:\Control Panel\JumpBagPrecreated' -Recurse } }
    @{ Name = 'Run key'; Match = 'CurrentVersion\\Run\\JumpBagTweak'; Check = { RegValue 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' JumpBagTweak }; Apply = { SetReg 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' JumpBagTweak 'notepad.exe' 'String' } }
    @{ Name = 'Recent documents'; Match = 'Explorer\\Advanced\\Start_TrackDocs'; Check = { RegValue $adv Start_TrackDocs }; Apply = { SetReg $adv Start_TrackDocs 0 } }
    @{ Name = 'Sync provider ads'; Match = 'Explorer\\Advanced\\ShowSyncProviderNotifications'; Check = { RegValue $adv ShowSyncProviderNotifications }; Apply = { SetReg $adv ShowSyncProviderNotifications 0 } }
    @{ Name = 'Auto end tasks'; Match = 'Control Panel\\Desktop\\AutoEndTasks'; Check = { RegValue 'HKCU:\Control Panel\Desktop' AutoEndTasks }; Apply = { SetReg 'HKCU:\Control Panel\Desktop' AutoEndTasks '1' 'String' } }
    @{ Name = 'User variable'; Match = 'HKCU\\Environment\\JUMPBAG_TWEAK'; Check = { RegValue 'HKCU:\Environment' JUMPBAG_TWEAK }; Apply = { [Environment]::SetEnvironmentVariable('JUMPBAG_TWEAK', '1', 'User') } }

    # Registry, the machine
    @{ Name = 'Telemetry policy'; Match = 'Policies\\Microsoft\\Windows\\DataCollection'; Check = { RegValue 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DataCollection' AllowTelemetry }; Apply = { SetReg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DataCollection' AllowTelemetry 0 } }
    @{ Name = 'Cortana policy'; Match = 'Policies\\Microsoft\\Windows\\Windows Search'; Check = { RegValue 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Windows Search' AllowCortana }; Apply = { SetReg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Windows Search' AllowCortana 0 } }
    @{ Name = 'Consumer features'; Match = 'Policies\\Microsoft\\Windows\\CloudContent'; Check = { RegValue 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\CloudContent' DisableWindowsConsumerFeatures }; Apply = { SetReg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\CloudContent' DisableWindowsConsumerFeatures 1 } }
    @{ Name = 'Game DVR policy'; Match = 'Policies\\Microsoft\\Windows\\GameDVR'; Check = { RegValue 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\GameDVR' AllowGameDVR }; Apply = { SetReg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\GameDVR' AllowGameDVR 0 } }
    @{ Name = 'Widgets policy'; Match = 'Policies\\Microsoft\\Dsh'; Check = { RegValue 'HKLM:\SOFTWARE\Policies\Microsoft\Dsh' AllowNewsAndInterests }; Apply = { SetReg 'HKLM:\SOFTWARE\Policies\Microsoft\Dsh' AllowNewsAndInterests 0 } }
    @{ Name = 'Activity feed'; Match = 'Windows\\System\\EnableActivityFeed'; Check = { RegValue 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\System' EnableActivityFeed }; Apply = { SetReg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\System' EnableActivityFeed 0 } }
    @{ Name = 'System responsiveness'; Match = 'SystemProfile\\SystemResponsiveness'; Check = { RegValue 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile' SystemResponsiveness }; Apply = { SetReg 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile' SystemResponsiveness 0 } }
    @{ Name = 'Paging executive'; Match = 'Memory Management\\DisablePagingExecutive'; Check = { RegValue 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management' DisablePagingExecutive }; Apply = { SetReg 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management' DisablePagingExecutive 1 } }
    @{ Name = 'Machine PATH'; Match = 'Session Manager\\Environment\\Path'; Check = { RawValue $sessionEnv Path }; Apply = { SetReg $sessionEnv Path ((RawValue $sessionEnv Path) + ';C:\Tools') 'ExpandString' } }

    # Services
    @{ Name = 'DiagTrack'; Match = 'DiagTrack start type'; Check = { "$((Get-Service DiagTrack).StartType)" }; Apply = { sc.exe config DiagTrack start= disabled | Out-Null; if ($LASTEXITCODE) { throw 'sc failed' } } }
    @{ Name = 'dmwappushservice'; Match = 'dmwappushservice start type'; Check = { "$((Get-Service dmwappushservice).StartType)" }; Apply = { sc.exe config dmwappushservice start= disabled | Out-Null; if ($LASTEXITCODE) { throw 'sc failed' } } }
    @{ Name = 'MapsBroker'; Match = 'MapsBroker (start type|delayed start)'; Check = { "$((Get-Service MapsBroker).StartType)" }; Apply = { sc.exe config MapsBroker start= disabled | Out-Null; if ($LASTEXITCODE) { throw 'sc failed' } } }
    @{ Name = 'lfsvc'; Match = 'lfsvc start type'; Check = { "$((Get-Service lfsvc).StartType)" }; Apply = { sc.exe config lfsvc start= disabled | Out-Null; if ($LASTEXITCODE) { throw 'sc failed' } } }
    @{ Name = 'Spooler'; Match = 'Spooler start type'; Check = { "$((Get-Service Spooler).StartType)" }; Apply = { sc.exe config Spooler start= disabled | Out-Null; if ($LASTEXITCODE) { throw 'sc failed' } } }
    @{ Name = 'Scheduled defrag'; Match = 'Defrag\\ScheduledDefrag '; Check = { TaskState '\Microsoft\Windows\Defrag\ScheduledDefrag' }; Apply = { Disable-ScheduledTask -TaskPath '\Microsoft\Windows\Defrag\' -TaskName 'ScheduledDefrag' | Out-Null } }
    @{ Name = 'RemoteRegistry'; Match = 'RemoteRegistry start type'; Check = { "$((Get-Service RemoteRegistry).StartType)" }; Apply = { sc.exe config RemoteRegistry start= demand | Out-Null; if ($LASTEXITCODE) { throw 'sc failed' } } }

    # Scheduled tasks
    @{ Name = 'Compatibility Appraiser'; Match = 'Application Experience\\Microsoft Compatibility Appraiser'; Check = { TaskState '\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser' }; Apply = { Disable-ScheduledTask -TaskPath '\Microsoft\Windows\Application Experience\' -TaskName 'Microsoft Compatibility Appraiser' | Out-Null } }
    @{ Name = 'CEIP Consolidator'; Match = 'Customer Experience Improvement Program\\Consolidator'; Check = { TaskState '\Microsoft\Windows\Customer Experience Improvement Program\Consolidator' }; Apply = { Disable-ScheduledTask -TaskPath '\Microsoft\Windows\Customer Experience Improvement Program\' -TaskName 'Consolidator' | Out-Null } }
    @{ Name = 'Feedback DmClient'; Match = 'Feedback\\Siuf\\DmClient '; Check = { TaskState '\Microsoft\Windows\Feedback\Siuf\DmClient' }; Apply = { Disable-ScheduledTask -TaskPath '\Microsoft\Windows\Feedback\Siuf\' -TaskName 'DmClient' | Out-Null } }
    @{ Name = 'Deleted task'; Match = 'Maps\\MapsUpdateTask'; Check = { TaskState '\Microsoft\Windows\Maps\MapsUpdateTask' }; Apply = { Unregister-ScheduledTask -TaskPath '\Microsoft\Windows\Maps\' -TaskName 'MapsUpdateTask' -Confirm:$false } }
    @{ Name = 'Added task'; Match = '\\JumpBagTest\\Added'; Check = { TaskState '\JumpBagTest\Added' }; Apply = { Register-ScheduledTask -TaskPath '\JumpBagTest\' -TaskName 'Added' -Action (New-ScheduledTaskAction -Execute 'notepad.exe') -Trigger (New-ScheduledTaskTrigger -AtLogOn) | Out-Null } }

    # Files
    @{ Name = 'hosts'; Match = 'drivers\\etc\\hosts'; Check = { FileState $hosts }; Apply = { Add-Content -LiteralPath $hosts -Value '0.0.0.0 telemetry.example.com' } }
    @{ Name = '.wslconfig'; Match = '\.wslconfig'; Check = { FileState $wslconfig }; Apply = { Set-Content -LiteralPath $wslconfig -Value "[wsl2]`nmemory=4GB" } }
    @{ Name = 'Startup file'; Match = 'jumpbag-tweak\.cmd'; Check = { FileState $startupFile }; Apply = { Set-Content -LiteralPath $startupFile -Value '@echo off' } }

    # Power, firewall, Defender, features, boot
    @{ Name = 'Monitor timeout'; Match = 'Turn off display after \(plugged in\)'; Check = { MonitorTimeout }; Apply = { powercfg /change monitor-timeout-ac 0; if ($LASTEXITCODE) { throw 'powercfg failed' } } }
    @{ Name = 'Firewall rule'; Match = "firewall rule 'JumpBag test block'"; Check = { @(Get-NetFirewallRule -DisplayName 'JumpBag test block' -ErrorAction SilentlyContinue).Count }; Apply = { New-NetFirewallRule -DisplayName 'JumpBag test block' -Direction Outbound -RemoteAddress 203.0.113.9 -Action Block | Out-Null } }
    @{ Name = 'Defender exclusion'; Match = 'ExclusionPath: C:\\JumpBagDev'; Check = { "$((Get-MpPreference).ExclusionPath -contains 'C:\JumpBagDev')" }; Apply = { Add-MpPreference -ExclusionPath 'C:\JumpBagDev' } }
    @{ Name = 'Windows feature'; Match = 'TelnetClient'; Check = { "$((Get-WindowsOptionalFeature -Online -FeatureName TelnetClient).State)" }; Apply = { Enable-WindowsOptionalFeature -Online -FeatureName TelnetClient -NoRestart | Out-Null } }
    @{ Name = 'Boot menu timeout'; Match = 'boot entry .*: timeout'; Check = { ((bcdedit /enum '{bootmgr}') | Select-String '^timeout').ToString() }; Apply = { bcdedit /timeout 7 | Out-Null; if ($LASTEXITCODE) { throw 'bcdedit failed' } } }
)

$log = Join-Path $Results 'time-machine.log'
function Say([string] $Text) { $Text | Out-File $log -Append -Encoding utf8 }

# 1. Every tweak's state before, then the checkpoint, then the tweaks.
foreach ($t in $tweaks) {
    try { $t.Before = "$(& $t.Check)" } catch { $t.Before = "<unreadable: $($_.Exception.Message)>" }
}

$checkpoint = JumpBag @('checkpoint', 'before-debloat', '--no-restore-point')
Say "== checkpoint (exit $($checkpoint.Code))`n$($checkpoint.Output)"
if ($checkpoint.Code -ne 0) { throw 'jumpbag checkpoint failed' }

foreach ($t in $tweaks) {
    try {
        & $t.Apply
        $t.Applied = $true
        $t.After = "$(& $t.Check)"
        if ($t.After -eq $t.Before) { $t.Applied = $false; $t.Why = "no change: it was already '$($t.Before)'" }
    }
    catch {
        $t.Applied = $false
        $t.Why = $_.Exception.Message
    }
}

# 2. diff lists every tweak.
$diff = JumpBag @('diff', '--json')
Say "== diff (exit $($diff.Code))`n$($diff.Output)"
$changes = ($diff.Stdout | ConvertFrom-Json).changes
$lines = @($changes | ForEach-Object { "$($_.area) $($_.item) $($_.before) $($_.after)" })
foreach ($t in $tweaks | Where-Object { $_.Applied }) {
    $t.Listed = [bool]($lines | Where-Object { $_ -match $t.Match })
}

# 3. rollback puts every tweak back; a second diff finds nothing left.
$plan = JumpBag @('rollback')
Say "== rollback plan (exit $($plan.Code))`n$($plan.Output)"
$rollback = JumpBag @('rollback', '--yes')
Say "== rollback (exit $($rollback.Code))`n$($rollback.Output)"
foreach ($t in $tweaks | Where-Object { $_.Applied }) {
    try { $t.Restored = "$(& $t.Check)" } catch { $t.Restored = "<unreadable: $($_.Exception.Message)>" }
    $t.Back = $t.Restored -eq $t.Before
}

$again = JumpBag @('diff', '--json')
Say "== diff after rollback (exit $($again.Code))`n$($again.Output)"
$left = @(($again.Stdout | ConvertFrom-Json).changes | Where-Object { -not $_.cantPutBack })

$applied = @($tweaks | Where-Object { $_.Applied })
$report = [ordered]@{
    tweaks = $tweaks.Count
    applied = $applied.Count
    listed = @($applied | Where-Object { $_.Listed }).Count
    restored = @($applied | Where-Object { $_.Back }).Count
    rollbackExit = $rollback.Code
    finalDiffExit = $again.Code
    leftAfterRollback = @($left | ForEach-Object { "$($_.area): $($_.what) $($_.item)" })
    notApplicable = @($tweaks | Where-Object { -not $_.Applied } | ForEach-Object { "$($_.Name): $($_.Why)" })
    notListed = @($applied | Where-Object { -not $_.Listed } | ForEach-Object { $_.Name })
    notRestored = @($applied | Where-Object { -not $_.Back } | ForEach-Object { "$($_.Name): before '$($_.Before)', after rollback '$($_.Restored)'" })
}
$report | ConvertTo-Json -Depth 4 | Out-File (Join-Path $Results 'time-machine.json') -Encoding utf8
$passed = $report.applied -ge 40 -and $report.listed -eq $report.applied -and $report.restored -eq $report.applied -and $report.rollbackExit -eq 0 -and $report.finalDiffExit -eq 0 -and $report.leftAfterRollback.Count -eq 0
Say "== result: $($report.applied) applied, $($report.listed) listed, $($report.restored) restored; $($report.leftAfterRollback.Count) other change(s) left"
if ($passed) { exit 0 } else { exit 1 }
