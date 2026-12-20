<#
.SYNOPSIS
    Runs tests\sandbox\tweak-tools.ps1 for one tool in the clean VM, for what Windows Sandbox lacks: Defender
    (Sophia Script stops without it) and the Store apps a debloat script removes.

.DESCRIPTION
    1. Restores the VM's "clean" checkpoint (New-CleanVm.ps1 made it) and starts it.
    2. Over PowerShell Direct: turns on automatic sign-in for the test account, copies the JumpBag release and
       the test in, and restarts, so the tool runs on a signed-in desktop as a person would run it.
    3. Runs the test as that account, elevated, from a scheduled task in the signed-in session, and waits for
       its results file.
    4. Copies the results to -Results and turns the VM off. Its next run restores "clean" again.

    Needs administrator rights (Hyper-V) and the VM's credential.txt. Nothing runs on this PC itself.

.EXAMPLE
    .\Invoke-TweakToolsInVm.ps1 -Tool Sophia -Release ..\..\artifacts\release\jumpbag-0.1.0-win-x64
#>
param(
    [Parameter(Mandatory)] [ValidateSet('None', 'WinUtil', 'Win11Debloat', 'Sophia')] [string] $Tool,
    [Parameter(Mandatory)] [string] $Release,
    [string] $VMName = 'jumpbag-clean',
    [string] $CredentialFile = (Join-Path $(if (Test-Path 'D:\VMs') { 'D:\VMs' } else { "$env:USERPROFILE\VMs" }) 'jumpbag-clean\credential.txt'),
    # Default: artifacts\tweak-tools-results\<time> in the repository.
    [string] $Results,
    [int] $TimeoutMinutes = 45
)

$ErrorActionPreference = 'Stop'
if (-not $Results) { $Results = Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) "artifacts\tweak-tools-results\$(Get-Date -Format yyyyMMdd-HHmmss)" }
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this elevated (or through jumpbag exec): Hyper-V needs administrator rights.' }
$Release = (Resolve-Path -LiteralPath $Release).Path
if (-not (Test-Path (Join-Path $Release 'jumpbag.exe'))) { throw "$Release has no jumpbag.exe; pass an unzipped release folder." }
if (Get-Process -Name 'WindowsSandbox*' -ErrorAction SilentlyContinue) { throw 'A Windows Sandbox is running: close it first. It and the VM together need more memory than most PCs have.' }
# Every write in the guest grows the checkpoint's differencing disk, and Hyper-V pauses the VM when its drive fills.
$vmDrive = Split-Path -Qualifier (Get-VM -Name $VMName).Path
function Get-FreeGB { [math]::Round((Get-PSDrive ($vmDrive.TrimEnd(':'))).Free / 1GB, 1) }
# If this PC sleeps, the VM pauses with it and the wait below runs out in the meantime: keep the PC awake until this
# script ends (the request ends with the process).
if (-not ('VmRun.Power' -as [type])) {
    Add-Type -Namespace VmRun -Name Power -MemberDefinition '[DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint flags);'
}
# ES_CONTINUOUS | ES_SYSTEM_REQUIRED (0x80000001; PowerShell 5.1 reads that hex literal as a negative Int32).
[void][VmRun.Power]::SetThreadExecutionState([uint32]2147483649)

$lines = Get-Content -LiteralPath $CredentialFile
$user = ($lines | Where-Object { $_ -like 'user: *' }) -replace '^user: ', ''
$password = ($lines | Where-Object { $_ -like 'password: *' }) -replace '^password: ', ''
$credential = New-Object Management.Automation.PSCredential($user, (ConvertTo-SecureString $password -AsPlainText -Force))

function Wait-Guest([scriptblock] $Ready, [int] $Minutes = 10) {
    $deadline = (Get-Date).AddMinutes($Minutes)
    while ((Get-Date) -lt $deadline) {
        try { if (Invoke-Command -VMName $VMName -Credential $credential -ScriptBlock $Ready -ErrorAction Stop) { return } } catch { }
        Start-Sleep -Seconds 10
    }
    throw "The VM wasn't ready within $Minutes minutes."
}

Write-Host "== $Tool in ${VMName}: restoring 'clean'"
Stop-VM -Name $VMName -TurnOff -Force -ErrorAction SilentlyContinue
Restore-VMSnapshot -VMName $VMName -Name 'clean' -Confirm:$false
# Restoring dropped the last run's differencing disk, so this is the space this run has.
if ((Get-FreeGB) -lt 15) { throw "$vmDrive has $(Get-FreeGB) GB free; a run can write 15 GB or more. Free some space first." }
Start-VM -Name $VMName
Wait-Guest { $true }

$session = New-PSSession -VMName $VMName -Credential $credential
try {
    Invoke-Command -Session $session -ScriptBlock {
        param($User, $Password)
        $winlogon = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
        Set-ItemProperty $winlogon AutoAdminLogon '1'
        Set-ItemProperty $winlogon DefaultUserName $User
        Set-ItemProperty $winlogon DefaultPassword $Password
        Set-ItemProperty $winlogon DefaultDomainName '.'
        # Setup's one automatic sign-in left AutoLogonCount at 0, which makes Windows clear the values above at boot.
        Remove-ItemProperty $winlogon AutoLogonCount -ErrorAction SilentlyContinue
        # The image is a few cumulative updates behind: left alone, Windows Update downloads and stages them during
        # the run, writing 20 GB or more and filling the VM's drive. Pause it as Settings' "Pause updates" does,
        # before the test's checkpoint, so the pause is part of the starting state rather than the diff.
        $ux = 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings'
        $start = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        $end = (Get-Date).ToUniversalTime().AddDays(7).ToString('yyyy-MM-ddTHH:mm:ssZ')
        foreach ($name in 'PauseUpdatesStartTime', 'PauseFeatureUpdatesStartTime', 'PauseQualityUpdatesStartTime') { Set-ItemProperty $ux $name $start }
        foreach ($name in 'PauseUpdatesExpiryTime', 'PauseFeatureUpdatesEndTime', 'PauseQualityUpdatesEndTime') { Set-ItemProperty $ux $name $end }
        Stop-Service wuauserv, UsoSvc -Force -ErrorAction SilentlyContinue
        Remove-Item C:\JumpBagTest -Recurse -Force -ErrorAction SilentlyContinue
        New-Item -ItemType Directory -Force -Path C:\JumpBagTest\results | Out-Null
    } -ArgumentList $user, $password
    Copy-Item -ToSession $session -Path $Release -Destination 'C:\JumpBagTest\release' -Recurse
    Copy-Item -ToSession $session -Path (Join-Path (Split-Path $PSScriptRoot -Parent) 'sandbox\tweak-tools.ps1') -Destination 'C:\JumpBagTest\tweak-tools.ps1'
}
finally { Remove-PSSession $session }

Write-Host '== restarting into a signed-in desktop'
$booted = Invoke-Command -VMName $VMName -Credential $credential -ScriptBlock { (Get-CimInstance Win32_OperatingSystem).LastBootUpTime }
# The restart can drop the connection before the command returns.
try { Invoke-Command -VMName $VMName -Credential $credential -ScriptBlock { Restart-Computer -Force } } catch { }
# Explorer runs only once someone is signed in, and the test account is the only one.
$signedIn = [scriptblock]::Create("((Get-CimInstance Win32_OperatingSystem).LastBootUpTime -gt [datetime]'$($booted.ToString('o'))') -and [bool](Get-Process explorer -ErrorAction SilentlyContinue)")
Wait-Guest $signedIn -Minutes 15

Write-Host "== running the test for $Tool (up to $TimeoutMinutes minutes)"
Invoke-Command -VMName $VMName -Credential $credential -ScriptBlock {
    param($Tool, $User)
    $arguments = "-NoProfile -ExecutionPolicy Bypass -File C:\JumpBagTest\tweak-tools.ps1 -Tool $Tool -Exe C:\JumpBagTest\release\jumpbag.exe -Results C:\JumpBagTest\results -IAmInADisposableVm"
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $arguments -WorkingDirectory 'C:\JumpBagTest'
    $principal = New-ScheduledTaskPrincipal -UserId $User -LogonType Interactive -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Hours 2)
    Register-ScheduledTask -TaskName 'JumpBagTweakTools' -Action $action -Principal $principal -Settings $settings -Force | Out-Null
    Start-ScheduledTask -TaskName 'JumpBagTweakTools'
} -ArgumentList $Tool, $user

$resultFile = "C:\JumpBagTest\results\tweak-tools-$Tool.json"
$deadline = (Get-Date).AddMinutes($TimeoutMinutes)
$done = $false
while (-not $done -and (Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 30
    if ((Get-FreeGB) -lt 2) {
        Stop-VM -Name $VMName -TurnOff -Force
        throw "$vmDrive is nearly full ($(Get-FreeGB) GB free): the VM was turned off before Hyper-V paused it. Restore 'clean' to get the space back."
    }
    try { $done = Invoke-Command -VMName $VMName -Credential $credential -ScriptBlock { param($f) Test-Path $f } -ArgumentList $resultFile -ErrorAction Stop } catch { }
}

New-Item -ItemType Directory -Force -Path $Results | Out-Null
$session = New-PSSession -VMName $VMName -Credential $credential
try {
    foreach ($name in (Invoke-Command -Session $session -ScriptBlock { Get-ChildItem C:\JumpBagTest\results -File | ForEach-Object Name })) {
        $guestPath = "C:\JumpBagTest\results\$name"
        try { Copy-Item -FromSession $session -Path $guestPath -Destination $Results -Force -ErrorAction Stop }
        catch {
            # Something the tool started can outlive it and keep its output open (WinUtil's Disk Cleanup does):
            # read the file with sharing instead.
            $text = Invoke-Command -Session $session -ScriptBlock {
                param($Path)
                $stream = [IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite')
                try { (New-Object IO.StreamReader($stream)).ReadToEnd() } finally { $stream.Dispose() }
            } -ArgumentList $guestPath
            Set-Content -LiteralPath (Join-Path $Results $name) -Value $text -Encoding UTF8
        }
    }
}
finally { Remove-PSSession $session }
Stop-VM -Name $VMName -TurnOff -Force

if (-not $done) { throw "No results within $TimeoutMinutes minutes; whatever the test wrote is in $Results." }
Write-Host "Done: $(Join-Path $Results "tweak-tools-$Tool.json")"
