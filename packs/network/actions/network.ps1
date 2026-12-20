# Network: the fixes suggested by the network diagnosis (jumpbag network diagnose).
# The engine imports the Windows network modules for the commands each action lists.
# Rollback functions receive the state their action captured as -Captured.

# ----- DNS -----

function FlushDns {
    ipconfig.exe /flushdns | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "ipconfig /flushdns failed (exit code $LASTEXITCODE)." }
    return @{ flushed = $true }
}

function SetDnsServers {
    param([string] $Adapter, [string[]] $Servers)

    # Windows keeps one list for IPv4 and one for IPv6, and replaces only those it gets servers for.
    Set-DnsClientServerAddress -InterfaceAlias $Adapter -ResetServerAddresses
    Set-DnsClientServerAddress -InterfaceAlias $Adapter -ServerAddresses $Servers
    ipconfig.exe /flushdns | Out-Null
}

function SetDnsAutomatic {
    param([string] $Adapter)
    Set-DnsClientServerAddress -InterfaceAlias $Adapter -ResetServerAddresses
    ipconfig.exe /flushdns | Out-Null
}

function RestoreDnsServers {
    param([string] $Adapter, [hashtable] $Captured)

    if (-not $Captured.exists) { return }
    Set-DnsClientServerAddress -InterfaceAlias $Adapter -ResetServerAddresses
    $servers = @($Captured.static)
    if ($servers.Count -gt 0) {
        Set-DnsClientServerAddress -InterfaceAlias $Adapter -ServerAddresses $servers
    }
    ipconfig.exe /flushdns | Out-Null
}

# ----- proxy (Settings, Network & internet, Proxy) -----
# DefaultConnectionSettings is what Windows uses; ProxyEnable and AutoConfigURL mirror it.
# Byte 8 holds the flags: 0x01 direct, 0x02 proxy server, 0x04 setup script, 0x08 detect automatically.

function ConvertTo-DirectConnection {
    param([byte[]] $Settings)

    $Settings[8] = [byte](($Settings[8] -band 0xF9) -bor 0x01)
    $Settings[4] = [byte](($Settings[4] + 1) % 256) # change counter
    return , $Settings
}

function GetProxyState {
    $settings = Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
    $connections = Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings\Connections' -ErrorAction SilentlyContinue
    $flags = -1
    if ($connections -and $connections.DefaultConnectionSettings -and $connections.DefaultConnectionSettings.Length -ge 12) {
        $flags = [int] $connections.DefaultConnectionSettings[8]
    }

    return @{
        proxyEnable = if ($null -eq $settings.ProxyEnable) { -1 } else { [int] $settings.ProxyEnable }
        proxyServer = "$($settings.ProxyServer)"
        hasAutoConfigUrl = $null -ne $settings.AutoConfigURL
        autoConfigUrl = "$($settings.AutoConfigURL)"
        flags = $flags
    }
}

function DisableProxy {
    Set-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -Name ProxyEnable -Value 0 -Type DWord
    Remove-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -Name AutoConfigURL -ErrorAction SilentlyContinue

    $connections = Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings\Connections' -ErrorAction SilentlyContinue
    if ($connections -and $connections.DefaultConnectionSettings -and $connections.DefaultConnectionSettings.Length -ge 12) {
        $direct = ConvertTo-DirectConnection -Settings $connections.DefaultConnectionSettings
        Set-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings\Connections' -Name DefaultConnectionSettings -Value $direct -Type Binary
    }
}

function TestProxyOff {
    $state = GetProxyState
    return ($state.proxyEnable -le 0) -and (-not $state.hasAutoConfigUrl) -and ($state.flags -lt 0 -or ($state.flags -band 0x06) -eq 0)
}

function RestoreProxy {
    param([hashtable] $Captured)

    if ($Captured.proxyEnable -ge 0) {
        Set-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -Name ProxyEnable -Value $Captured.proxyEnable -Type DWord
    }
    else {
        Remove-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -Name ProxyEnable -ErrorAction SilentlyContinue
    }

    if ($Captured.hasAutoConfigUrl) {
        Set-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -Name AutoConfigURL -Value $Captured.autoConfigUrl -Type String
    }
    else {
        Remove-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -Name AutoConfigURL -ErrorAction SilentlyContinue
    }

    $connections = Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings\Connections' -ErrorAction SilentlyContinue
    if ($Captured.flags -ge 0 -and $connections -and $connections.DefaultConnectionSettings -and $connections.DefaultConnectionSettings.Length -ge 12) {
        $settings = $connections.DefaultConnectionSettings
        $settings[8] = [byte] $Captured.flags
        $settings[4] = [byte](($settings[4] + 1) % 256)
        Set-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings\Connections' -Name DefaultConnectionSettings -Value $settings -Type Binary
    }
}

# ----- WinHTTP proxy (machine-wide, netsh winhttp) -----
# netsh keeps it in WinHttpSettings, laid out like DefaultConnectionSettings up to the bypass list:
# byte 8 holds the flags, 0x02 meaning a proxy server is set. No value at all also means direct.

function Test-WinHttpBlobDirect {
    param([byte[]] $Blob)
    return ($null -eq $Blob) -or ($Blob.Length -lt 12) -or (($Blob[8] -band 0x02) -eq 0)
}

function GetWinHttpProxy {
    $connections = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Internet Settings\Connections' -ErrorAction SilentlyContinue
    $blob = if ($connections) { $connections.WinHttpSettings } else { $null }
    # The bytes as a list of numbers, so the saved state is plain JSON the journal and undo compare exactly
    # (casts to and from byte arrays keep it exact).
    return @{
        exists = $null -ne $blob
        settings = if ($null -ne $blob) { @($blob | ForEach-Object { [int] $_ }) } else { @() }
    }
}

function ResetWinHttpProxy {
    $output = (& netsh.exe winhttp reset proxy 2>&1 | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) { throw "netsh winhttp reset proxy failed (exit $LASTEXITCODE): $output" }
}

function TestWinHttpDirect {
    $connections = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Internet Settings\Connections' -ErrorAction SilentlyContinue
    $blob = if ($connections) { $connections.WinHttpSettings } else { $null }
    return Test-WinHttpBlobDirect -Blob $blob
}

function RestoreWinHttpProxy {
    param([hashtable] $Captured)
    if ($Captured.exists) {
        Set-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Internet Settings\Connections' -Name WinHttpSettings -Value ([byte[]] @($Captured.settings)) -Type Binary
    }
    else {
        Remove-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Internet Settings\Connections' -Name WinHttpSettings -ErrorAction SilentlyContinue
    }
}

# ----- IP address (IPv4) -----

function GetIpConfig {
    param([string] $Adapter)

    $interface = Get-NetIPInterface -InterfaceAlias $Adapter -AddressFamily IPv4 -ErrorAction SilentlyContinue
    if (-not $interface) { return @{ exists = $false } }

    $addresses = @(Get-NetIPAddress -InterfaceAlias $Adapter -AddressFamily IPv4 -ErrorAction SilentlyContinue |
            Where-Object { "$($_.PrefixOrigin)" -eq 'Manual' } |
            ForEach-Object { "$($_.IPAddress)/$($_.PrefixLength)" } |
            Sort-Object)
    $gateways = @(Get-NetRoute -InterfaceAlias $Adapter -AddressFamily IPv4 -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue |
            Where-Object { "$($_.Protocol)" -eq 'NetMgmt' } |
            ForEach-Object { "$($_.NextHop)" } |
            Sort-Object)

    return @{ exists = $true; dhcp = "$($interface.Dhcp)"; addresses = $addresses; gateways = $gateways }
}

function SetIpAutomatic {
    param([string] $Adapter)

    Get-NetIPAddress -InterfaceAlias $Adapter -AddressFamily IPv4 -ErrorAction SilentlyContinue |
        Where-Object { "$($_.PrefixOrigin)" -eq 'Manual' } |
        Remove-NetIPAddress -Confirm:$false
    Get-NetRoute -InterfaceAlias $Adapter -AddressFamily IPv4 -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue |
        Where-Object { "$($_.Protocol)" -eq 'NetMgmt' } |
        Remove-NetRoute -Confirm:$false
    Set-NetIPInterface -InterfaceAlias $Adapter -AddressFamily IPv4 -Dhcp Enabled

    # Ask the router for an address now. Otherwise Windows may wait minutes for its next DHCP retry,
    # and the dead-man's switch would revert a fix that works. If no DHCP server answers, the switch
    # reverts the change, which is what should happen.
    ipconfig.exe /renew $Adapter | Out-Null
}

function TestIpAutomatic {
    param([string] $Adapter)
    $state = GetIpConfig -Adapter $Adapter
    return $state.exists -and $state.dhcp -eq 'Enabled' -and @($state.addresses).Count -eq 0
}

function RestoreIpConfig {
    param([string] $Adapter, [hashtable] $Captured)

    if (-not $Captured.exists) { return }
    $wanted = @($Captured.addresses)
    if ($Captured.dhcp -eq 'Disabled') {
        Set-NetIPInterface -InterfaceAlias $Adapter -AddressFamily IPv4 -Dhcp Disabled
    }

    # Remove addresses the saved state didn't have (on a fixed configuration, DHCP's too), then add the missing ones.
    foreach ($address in @(Get-NetIPAddress -InterfaceAlias $Adapter -AddressFamily IPv4 -ErrorAction SilentlyContinue)) {
        $text = "$($address.IPAddress)/$($address.PrefixLength)"
        $origin = "$($address.PrefixOrigin)"
        $stale = ($origin -eq 'Manual') -or ($origin -eq 'Dhcp' -and $Captured.dhcp -eq 'Disabled')
        if ($stale -and $wanted -notcontains $text) {
            Remove-NetIPAddress -InputObject $address -Confirm:$false
        }
    }

    $present = @(Get-NetIPAddress -InterfaceAlias $Adapter -AddressFamily IPv4 -ErrorAction SilentlyContinue | ForEach-Object { "$($_.IPAddress)/$($_.PrefixLength)" })
    foreach ($text in $wanted) {
        if ($present -notcontains $text) {
            $parts = $text.Split('/')
            New-NetIPAddress -InterfaceAlias $Adapter -AddressFamily IPv4 -IPAddress $parts[0] -PrefixLength ([int] $parts[1]) | Out-Null
        }
    }

    foreach ($gateway in @($Captured.gateways)) {
        if (-not (Get-NetRoute -InterfaceAlias $Adapter -DestinationPrefix '0.0.0.0/0' -NextHop $gateway -ErrorAction SilentlyContinue)) {
            New-NetRoute -InterfaceAlias $Adapter -DestinationPrefix '0.0.0.0/0' -NextHop $gateway | Out-Null
        }
    }
}

# ----- adapter -----

function RestartAdapter {
    param([string] $Adapter)
    Restart-NetAdapter -Name $Adapter -Confirm:$false
}

function TestAdapterUp {
    param([string] $Adapter)

    # Wi-Fi takes a few seconds to reconnect after a restart.
    for ($i = 0; $i -lt 30; $i++) {
        $current = Get-NetAdapter -Name $Adapter -ErrorAction SilentlyContinue
        if ($current -and "$($current.Status)" -eq 'Up') { return $true }
        Start-Sleep -Seconds 1
    }
    return $false
}

# ----- firewall -----

function Test-RuleName {
    param([string] $Rule)
    if ($Rule -match '[\*\?\[\]]') { throw "Name the rule exactly; wildcards are not allowed ('$Rule')." }
}

function TestBlockRule {
    param([string] $Rule)

    Test-RuleName -Rule $Rule
    $found = @(Get-NetFirewallRule -Name $Rule -PolicyStore PersistentStore -ErrorAction SilentlyContinue)
    if ($found.Count -ne 1) { throw "No firewall rule named '$Rule' among this PC's own rules. Rules from Group Policy can only be changed by whoever manages the policy." }
    if ("$($found[0].Action)" -ne 'Block') { throw "Rule '$Rule' is not a block rule. This action only turns off block rules." }
    if ("$($found[0].Enabled)" -ne 'True') { throw "Rule '$Rule' is already off." }
    return $true
}

function GetRuleState {
    param([string] $Rule)

    Test-RuleName -Rule $Rule
    $found = Get-NetFirewallRule -Name $Rule -PolicyStore PersistentStore -ErrorAction SilentlyContinue
    if (-not $found) { return @{ exists = $false } }
    return @{ exists = $true; enabled = "$($found.Enabled)"; action = "$($found.Action)" }
}

function DisableRule {
    param([string] $Rule)
    Test-RuleName -Rule $Rule
    Disable-NetFirewallRule -Name $Rule -PolicyStore PersistentStore
}

function TestRuleDisabled {
    param([string] $Rule)
    return (GetRuleState -Rule $Rule).enabled -eq 'False'
}

function RestoreRule {
    param([string] $Rule, [hashtable] $Captured)

    Test-RuleName -Rule $Rule
    if (-not $Captured.exists) { return }
    if ($Captured.enabled -eq 'True') {
        Enable-NetFirewallRule -Name $Rule -PolicyStore PersistentStore
    }
    else {
        Disable-NetFirewallRule -Name $Rule -PolicyStore PersistentStore
    }
}
