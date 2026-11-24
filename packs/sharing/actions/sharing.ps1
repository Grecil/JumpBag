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

# Rules in a group that apply to Private networks (never the Public-only or Any-profile variants).
function Get-PrivateRules {
    param([string] $Group)
    return , @(Get-NetFirewallRule -Group $Group | Where-Object { "$($_.Profile)" -match 'Private' })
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

function GetDiscovery {
    $service = Get-CimInstance -ClassName Win32_Service -Filter "Name = 'FDResPub'"
    return @{ rules = (Get-RuleStates -Rules (Get-PrivateRules -Group $DiscoveryGroup)); startMode = "$($service.StartMode)" }
}

function EnableDiscovery {
    $rules = Get-PrivateRules -Group $DiscoveryGroup
    foreach ($rule in $rules) { Set-NetFirewallRule -Name $rule.Name -Enabled True }
    # Lets other PCs list this one in their Network folder.
    Set-Service -Name FDResPub -StartupType Automatic
    Start-Service -Name FDResPub
    return @{ rulesEnabled = $rules.Count }
}

function TestDiscovery {
    $off = @(Get-PrivateRules -Group $DiscoveryGroup | Where-Object { "$($_.Enabled)" -ne 'True' })
    return $off.Count -eq 0
}

function RestoreDiscovery {
    param([hashtable] $Captured)
    Restore-RuleStates -States $Captured.rules
    $mode = switch ("$($Captured.startMode)") { 'Auto' { 'Automatic' } 'Disabled' { 'Disabled' } default { 'Manual' } }
    Set-Service -Name FDResPub -StartupType $mode
}

function GetFileSharing {
    return @{ rules = (Get-RuleStates -Rules (Get-PrivateRules -Group $FileSharingGroup)) }
}

function EnableFileSharing {
    $rules = Get-PrivateRules -Group $FileSharingGroup
    foreach ($rule in $rules) { Set-NetFirewallRule -Name $rule.Name -Enabled True }
    return @{ rulesEnabled = $rules.Count }
}

function TestFileSharing {
    $off = @(Get-PrivateRules -Group $FileSharingGroup | Where-Object { "$($_.Enabled)" -ne 'True' })
    return $off.Count -eq 0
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

function NotInRemoteSession {
    if ("$env:SESSIONNAME" -like 'RDP-*') { throw 'This session is itself a Remote Desktop connection; turning Remote Desktop off would cut it. Do it from the PC itself.' }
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
    return (GetRdp).denied -eq 1
}

function RestoreRdp {
    param([hashtable] $Captured)
    Set-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp' -Name UserAuthentication -Value $Captured.nla -Type DWord
    Set-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name fDenyTSConnections -Value $Captured.denied -Type DWord
    Restore-RuleStates -States $Captured.rules
}
