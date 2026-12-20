# File sharing between PCs and Remote Desktop: network profiles, firewall rule groups, and RDP.
# Firewall groups are named by their resource strings, which don't change with the display language.

$FileSharingGroup = '@FirewallAPI.dll,-28502'
$DiscoveryGroup = '@FirewallAPI.dll,-32752'
$RdpRules = @('RemoteDesktop-UserMode-In-TCP', 'RemoteDesktop-UserMode-In-UDP')

# ----- firewall rules, saved and restored one by one -----

function Get-RuleStates {
    param([object[]] $Rules)
    $states = @()
    foreach ($rule in @($Rules | Sort-Object -Property Name)) {
        $states += @{ name = "$($rule.Name)"; enabled = "$($rule.Enabled)"; profile = "$($rule.Profile)" }
    }
    return , $states
}

function Restore-RuleStates {
    param([object[]] $States)
    foreach ($state in $States) {
        $profiles = @("$($state.profile)".Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ })
        Set-NetFirewallRule -Name $state.name -Enabled $state.enabled -Profile $profiles
    }
}

# Rules in a group that apply to Private networks. Some Windows builds ship one rule for
# "Private, Public" together, so enabling also narrows each rule to Private (undo restores it).
function Get-PrivateRules {
    param([string] $Group)
    return , @(Get-NetFirewallRule -Group $Group | Where-Object { "$($_.Profile)" -match 'Private' })
}

# Without such rules there is nothing to turn on, and the action must say so instead of doing nothing.
function Assert-PrivateRules {
    param([string] $Group, [string] $Name)
    if ((Get-PrivateRules -Group $Group).Count -eq 0) {
        throw "This Windows has no $Name firewall rules for Private networks, so there is nothing to turn on here. Its rules may cover every network at once: Get-NetFirewallRule -Group '$Group' lists them."
    }
    return $true
}

function Enable-ForPrivateOnly {
    param([object[]] $Rules)
    foreach ($rule in $Rules) { Set-NetFirewallRule -Name $rule.Name -Enabled True -Profile Private }
}

# True when every Private rule in the group is on and none is open on Public; otherwise says which.
function Test-PrivateOnly {
    param([string] $Group)
    $rules = @(Get-NetFirewallRule -Group $Group | Where-Object { "$($_.Profile)" -match 'Private' })
    $wrong = @($rules | Where-Object { "$($_.Enabled)" -ne 'True' -or "$($_.Profile)" -match 'Public|Any' })
    if ($wrong.Count -gt 0) {
        throw "$($wrong.Count) rule(s) aren't on for Private networks only: $(@($wrong | ForEach-Object { "$($_.Name) ($($_.Enabled), $($_.Profile))" }) -join ', ')."
    }
    return $true
}

# ----- network profile -----

function GetCategory {
    param([string] $Adapter)
    $profile = Get-NetConnectionProfile -InterfaceAlias $Adapter -ErrorAction SilentlyContinue
    if (-not $profile) { throw "No connected network on '$Adapter'. get_sharing_status lists the adapters." }
    return @{ adapter = $Adapter; category = "$($profile.NetworkCategory)" }
}

function SetCategory {
    param([string] $Adapter, [string] $Category)
    Set-NetConnectionProfile -InterfaceAlias $Adapter -NetworkCategory $Category
}

function TestCategory {
    param([string] $Adapter, [string] $Category)
    return (GetCategory -Adapter $Adapter).category -eq $Category
}

function RestoreCategory {
    param([hashtable] $Captured)
    if ($Captured.category -in @('Public', 'Private')) {
        Set-NetConnectionProfile -InterfaceAlias $Captured.adapter -NetworkCategory $Captured.category
    }
}

# ----- network discovery and file sharing (Private networks only) -----

function HasDiscoveryRules {
    return (Assert-PrivateRules -Group $DiscoveryGroup -Name 'network discovery')
}

function HasFileSharingRules {
    return (Assert-PrivateRules -Group $FileSharingGroup -Name 'file and printer sharing')
}

function GetDiscovery {
    $service = Get-CimInstance -ClassName Win32_Service -Filter "Name = 'FDResPub'"
    return @{
        rules = (Get-RuleStates -Rules (Get-PrivateRules -Group $DiscoveryGroup))
        startMode = "$($service.StartMode)"
        delayedAutoStart = [bool]$service.DelayedAutoStart
    }
}

function EnableDiscovery {
    $rules = Get-PrivateRules -Group $DiscoveryGroup
    Enable-ForPrivateOnly -Rules $rules
    # Lets other PCs list this one in their Network folder.
    Set-Service -Name FDResPub -StartupType Automatic
    Start-Service -Name FDResPub
    return @{ rulesEnabled = $rules.Count }
}

function TestDiscovery {
    return (Test-PrivateOnly -Group $DiscoveryGroup)
}

function RestoreDiscovery {
    param([hashtable] $Captured)
    Restore-RuleStates -States $Captured.rules
    $current = Get-CimInstance -ClassName Win32_Service -Filter "Name = 'FDResPub'" -ErrorAction SilentlyContinue
    if ($current -and "$($current.StartMode)" -eq "$($Captured.startMode)" -and ([bool]$current.DelayedAutoStart -eq [bool]$Captured.delayedAutoStart)) {
        return
    }
    if ("$($Captured.startMode)" -eq 'Auto') {
        # sc.exe works for delayed-auto in Windows PowerShell 5.1 and clears DelayedAutoStart for start= auto.
        $scMode = if ($Captured.delayedAutoStart) { 'delayed-auto' } else { 'auto' }
        $output = (& sc.exe config FDResPub start= $scMode 2>&1 | Out-String).Trim()
        if ($LASTEXITCODE -ne 0) { throw "sc.exe config FDResPub start= $scMode failed (exit code $LASTEXITCODE): $output" }
        return
    }
    $mode = switch ("$($Captured.startMode)") { 'Disabled' { 'Disabled' } default { 'Manual' } }
    Set-Service -Name FDResPub -StartupType $mode
}

function GetFileSharing {
    return @{ rules = (Get-RuleStates -Rules (Get-PrivateRules -Group $FileSharingGroup)) }
}

function EnableFileSharing {
    $rules = Get-PrivateRules -Group $FileSharingGroup
    Enable-ForPrivateOnly -Rules $rules
    return @{ rulesEnabled = $rules.Count }
}

function TestFileSharing {
    return (Test-PrivateOnly -Group $FileSharingGroup)
}

function RestoreFileSharing {
    param([hashtable] $Captured)
    Restore-RuleStates -States $Captured.rules
}

# ----- Remote Desktop -----

function CanHostRdp {
    $edition = "$((Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').EditionID)"
    if ($edition -like 'Core*') { throw "Windows $edition (Home) can't be connected to with Remote Desktop. Quick Assist works instead, or an upgrade to Pro." }
    return $true
}

# A policy wins over the switch that these actions change.
function Get-RdpPolicy {
    param([string] $Name)
    return (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services' -ErrorAction SilentlyContinue).$Name
}

$RdpPolicyHelp = "It's under HKLM\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services. get_policies shows who manages this PC."

function NoPolicyKeepsRdpOn {
    if ((Get-RdpPolicy -Name 'fDenyTSConnections') -eq 0) {
        throw "A policy keeps Remote Desktop on, so this switch would change nothing. $RdpPolicyHelp"
    }
    return $true
}

function NoPolicyKeepsRdpOff {
    if ((Get-RdpPolicy -Name 'fDenyTSConnections') -eq 1) {
        throw "A policy keeps Remote Desktop off, so this switch would change nothing. $RdpPolicyHelp"
    }
    if ((Get-RdpPolicy -Name 'UserAuthentication') -eq 0) {
        throw "A policy turns off Network Level Authentication, so anyone who reaches this PC would get its sign-in screen. Change that policy first. $RdpPolicyHelp"
    }
    return $true
}

function Get-SessionProtocolType {
    if (-not ('JumpBagSharingWts' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class JumpBagSharingWts {
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    public static int ClientProtocolType() {
        IntPtr buffer;
        int bytes;
        // WTS_CURRENT_SESSION = -1, WTSClientProtocolType = 16 (0 console, 1 ICA, 2 RDP).
        if (!WTSQuerySessionInformationW(IntPtr.Zero, -1, 16, out buffer, out bytes) || buffer == IntPtr.Zero)
            return -1;
        try {
            return bytes >= 2 ? (ushort)Marshal.ReadInt16(buffer) : -1;
        } finally {
            WTSFreeMemory(buffer);
        }
    }
}
'@
    }
    return [JumpBagSharingWts]::ClientProtocolType()
}

function NotInRemoteSession {
    if ("$env:SESSIONNAME" -like 'RDP-*' -or (Get-SessionProtocolType) -eq 2) {
        throw 'This session is itself a Remote Desktop connection; turning Remote Desktop off would cut it. Do it from the PC itself.'
    }
    return $true
}

function GetRdp {
    return @{
        denied = [int] (Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server').fDenyTSConnections
        nla    = [int] (Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp').UserAuthentication
        rules  = (Get-RuleStates -Rules @($RdpRules | ForEach-Object { Get-NetFirewallRule -Name $_ }))
    }
}

function EnableRdp {
    Set-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp' -Name UserAuthentication -Value 1 -Type DWord
    Set-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name fDenyTSConnections -Value 0 -Type DWord
    # Only on Private and Domain networks, never Public Wi-Fi.
    foreach ($name in $RdpRules) { Set-NetFirewallRule -Name $name -Enabled True -Profile @('Domain', 'Private') }
}

function TestRdpOn {
    $state = GetRdp
    $closed = @($state.rules | Where-Object { $_.enabled -ne 'True' -or $_.profile -match 'Public|Any' })
    return $state.denied -eq 0 -and $state.nla -eq 1 -and $closed.Count -eq 0
}

function DisableRdp {
    Set-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name fDenyTSConnections -Value 1 -Type DWord
    foreach ($name in $RdpRules) { Set-NetFirewallRule -Name $name -Enabled False }
}

function TestRdpOff {
    $state = GetRdp
    $open = @($state.rules | Where-Object { $_.enabled -ne 'False' })
    return $state.denied -eq 1 -and $open.Count -eq 0
}

function RestoreRdp {
    param([hashtable] $Captured)
    $current = GetRdp
    if ($current.nla -ne $Captured.nla) {
        Set-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp' -Name UserAuthentication -Value $Captured.nla -Type DWord
    }
    if ($current.denied -ne $Captured.denied) {
        Set-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name fDenyTSConnections -Value $Captured.denied -Type DWord
    }
    $changedRules = @($Captured.rules | Where-Object {
        $wanted = $_
        $match = @($current.rules | Where-Object { $_.name -eq $wanted.name -and $_.enabled -eq $wanted.enabled -and $_.profile -eq $wanted.profile })
        $match.Count -eq 0
    })
    if ($changedRules.Count -gt 0) {
        Restore-RuleStates -States $changedRules
    }
}
