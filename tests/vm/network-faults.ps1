<#
.SYNOPSIS
    Network faults acceptance test: plant common network faults one at a time, check that the diagnosis
    finds each one and suggests the right fix, run that fix through the engine, and check the
    network works again. Runs INSIDE a disposable Windows (Windows Sandbox with networking, or a VM).

.DESCRIPTION
    Faults: DNS servers that don't answer, a fixed 169.254.x.x address (as when DHCP fails), a
    proxy that doesn't work, and a firewall rule that blocks web traffic.

    Refuses to run unless it is inside Windows Sandbox (user WDAGUtilityAccount) or -IAmInADisposableVm
    is given, because it really breaks and changes network settings.

    Writes network-faults-result.json and network-faults.log to -Output, and exits 0 when every fault
    was found and fixed.
#>
param(
    [Parameter(Mandatory)] [string] $JumpBag,
    [Parameter(Mandatory)] [string] $Packs,
    [Parameter(Mandatory)] [string] $Output,
    [switch] $IAmInADisposableVm
)

$ErrorActionPreference = 'Stop'
if ($env:USERNAME -ne 'WDAGUtilityAccount' -and -not $IAmInADisposableVm) {
    throw 'This test breaks the network on purpose. Run it only in Windows Sandbox or a disposable VM (pass -IAmInADisposableVm in a VM).'
}

New-Item -ItemType Directory -Force -Path $Output | Out-Null
$journal = Join-Path $Output 'journal'
$log = Join-Path $Output 'network-faults.log'
function Log([string] $text) { $text | Tee-Object -FilePath $log -Append | Out-Host }

function Invoke-JumpBag([string[]] $Arguments) {
    $output = & $JumpBag @Arguments --packs $Packs --journal $journal 2>&1 | ForEach-Object { "$_" }
    $output | ForEach-Object { Log "    $_" }
    return $LASTEXITCODE
}

function Get-Diagnosis {
    $diagnosis = (& $JumpBag network diagnose) -join "`n" | ConvertFrom-Json
    Log "    diagnosis: $($diagnosis.summary)"
    return $diagnosis
}

function Wait-Healthy([int] $Seconds) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    do {
        $diagnosis = Get-Diagnosis
        if (-not $diagnosis.firstBrokenLayer) { return $diagnosis }
        Start-Sleep -Seconds 5
    } while ((Get-Date) -lt $deadline)
    return $diagnosis
}

# ----- faults -----

$internetSettings = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'

function New-ProxySettings([string] $Server) {
    # The binary form Windows reads: version, change counter, flags (direct + proxy), then the
    # proxy server, bypass list and setup script address as length-prefixed text.
    $bytes = New-Object System.Collections.Generic.List[byte]
    $bytes.AddRange([BitConverter]::GetBytes([int] 0x46))
    $bytes.AddRange([BitConverter]::GetBytes([int] 100))
    $bytes.AddRange([BitConverter]::GetBytes([int] 0x03))
    $bytes.AddRange([BitConverter]::GetBytes([int] $Server.Length))
    $bytes.AddRange([Text.Encoding]::ASCII.GetBytes($Server))
    $bytes.AddRange([BitConverter]::GetBytes([int] 0))
    $bytes.AddRange([BitConverter]::GetBytes([int] 0))
    $bytes.AddRange([byte[]]::new(32))
    return , $bytes.ToArray()
}

$faults = [ordered]@{
    'dns servers that do not answer' = @{
        Layer = 'dns'
        Fix = 'network.dns.automatic'
        # Fixed through the offline command, answering its question as a person would.
        Answers = 'y'
        Plant = {
            Set-DnsClientServerAddress -InterfaceAlias $adapter -ServerAddresses '192.0.2.53'
            Clear-DnsClientCache
        }
        Clean = { Set-DnsClientServerAddress -InterfaceAlias $adapter -ResetServerAddresses }
    }
    'fixed 169.254 address' = @{
        Layer = 'ip'
        Fix = 'network.ip.automatic'
        # The fix switches to DHCP, which only helps where a DHCP server answers.
        Skip = { if (-not $hasDhcp) { 'this network gives the adapter a fixed address and has no DHCP server, so switching to DHCP cannot fix anything here; run it in a VM on a network with DHCP' } }
        Plant = {
            Set-NetIPInterface -InterfaceAlias $adapter -AddressFamily IPv4 -Dhcp Disabled
            Get-NetIPAddress -InterfaceAlias $adapter -AddressFamily IPv4 -ErrorAction SilentlyContinue | Remove-NetIPAddress -Confirm:$false
            Get-NetRoute -InterfaceAlias $adapter -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue | Remove-NetRoute -Confirm:$false
            New-NetIPAddress -InterfaceAlias $adapter -IPAddress '169.254.77.77' -PrefixLength 16 | Out-Null
        }
        Clean = { Restore-OriginalIp }
    }
    'proxy that does not work' = @{
        Layer = 'apps'
        Fix = 'network.proxy.disable'
        Plant = {
            New-Item -Path "$internetSettings\Connections" -Force | Out-Null
            Set-ItemProperty -Path $internetSettings -Name ProxyEnable -Value 1 -Type DWord
            Set-ItemProperty -Path $internetSettings -Name ProxyServer -Value '127.0.0.1:9' -Type String
            Set-ItemProperty -Path "$internetSettings\Connections" -Name DefaultConnectionSettings -Value (New-ProxySettings '127.0.0.1:9') -Type Binary
        }
        Clean = {
            Set-ItemProperty -Path $internetSettings -Name ProxyEnable -Value 0 -Type DWord
            Remove-ItemProperty -Path "$internetSettings\Connections" -Name DefaultConnectionSettings -ErrorAction SilentlyContinue
        }
    }
    'firewall rule blocking the web' = @{
        Layer = 'internet'
        Fix = 'network.firewall.block-rule.disable'
        Answers = 'yes' # a Confirm-tier change needs the word typed out
        Plant = {
            New-NetFirewallRule -Name 'jumpbag-test-block' -DisplayName 'JumpBag test: block web' -Direction Outbound -Action Block -Protocol TCP -RemotePort 80, 443 | Out-Null
        }
        Clean = { Remove-NetFirewallRule -Name 'jumpbag-test-block' -ErrorAction SilentlyContinue }
    }
}

function Get-OriginalIp {
    $interface = Get-NetIPInterface -InterfaceAlias $adapter -AddressFamily IPv4
    return @{
        Dhcp = "$($interface.Dhcp)"
        Addresses = @(Get-NetIPAddress -InterfaceAlias $adapter -AddressFamily IPv4 | Where-Object { "$($_.PrefixOrigin)" -ne 'WellKnown' } |
                ForEach-Object { @{ Address = $_.IPAddress; Prefix = $_.PrefixLength; Origin = "$($_.PrefixOrigin)" } })
        Gateways = @(Get-NetRoute -InterfaceAlias $adapter -AddressFamily IPv4 -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue | ForEach-Object NextHop)
        Dns = @((Get-DnsClientServerAddress -InterfaceAlias $adapter -AddressFamily IPv4).ServerAddresses)
    }
}

function Restore-OriginalIp {
    # Puts back exactly what the adapter had before any fault, DHCP or fixed.
    if ($originalIp.Dhcp -eq 'Enabled') {
        Get-NetIPAddress -InterfaceAlias $adapter -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { "$($_.PrefixOrigin)" -eq 'Manual' } | Remove-NetIPAddress -Confirm:$false
        Get-NetRoute -InterfaceAlias $adapter -AddressFamily IPv4 -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue | Where-Object { "$($_.Protocol)" -eq 'NetMgmt' } | Remove-NetRoute -Confirm:$false
        Set-NetIPInterface -InterfaceAlias $adapter -AddressFamily IPv4 -Dhcp Enabled
        ipconfig.exe /renew $adapter | Out-Null
        return
    }

    Set-NetIPInterface -InterfaceAlias $adapter -AddressFamily IPv4 -Dhcp Disabled
    Get-NetIPAddress -InterfaceAlias $adapter -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { "$($_.PrefixOrigin)" -ne 'WellKnown' } | Remove-NetIPAddress -Confirm:$false
    Get-NetRoute -InterfaceAlias $adapter -AddressFamily IPv4 -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue | Remove-NetRoute -Confirm:$false
    foreach ($address in $originalIp.Addresses) {
        New-NetIPAddress -InterfaceAlias $adapter -IPAddress $address.Address -PrefixLength $address.Prefix | Out-Null
    }
    foreach ($gateway in $originalIp.Gateways) {
        New-NetRoute -InterfaceAlias $adapter -DestinationPrefix '0.0.0.0/0' -NextHop $gateway | Out-Null
    }
}

# ----- run -----

Log '== Waiting for the network'
$start = Wait-Healthy 120
if ($start.firstBrokenLayer) { throw "The network doesn't work before any fault was planted: $($start.summary)" }
$adapter = @($start.adapters | Where-Object primary)[0].name
$originalIp = Get-OriginalIp
$hasDhcp = $originalIp.Dhcp -eq 'Enabled' -and @($originalIp.Addresses | Where-Object { $_.Origin -eq 'Dhcp' }).Count -gt 0
Log "   adapter: $adapter"
Log "   IPv4: DHCP $($originalIp.Dhcp); addresses $(($originalIp.Addresses | ForEach-Object { "$($_.Address)/$($_.Prefix) ($($_.Origin))" }) -join ', '); gateway $($originalIp.Gateways -join ', '); DNS $($originalIp.Dns -join ', ')"

$results = @()
foreach ($name in $faults.Keys) {
    $fault = $faults[$name]
    Log "== $name"
    if ($fault.Skip -and ($reason = & $fault.Skip)) {
        Log "   skipped: $reason"
        $results += [ordered]@{ fault = $name; skipped = $reason }
        continue
    }

    # Each fault starts from a working network, so one fault's leftovers can't mask the next.
    $ready = Wait-Healthy 300
    if ($ready.firstBrokenLayer) {
        Log "   not planted: the network still doesn't work after the previous fault ($($ready.summary))"
        $results += [ordered]@{ fault = $name; found = $false; fixed = $false; diagnosis = "not planted: $($ready.summary)" }
        continue
    }

    & $fault.Plant
    Start-Sleep -Seconds 3

    $diagnosis = Get-Diagnosis
    $fix = @($diagnosis.fixes | Where-Object action -eq $fault.Fix)[0]
    $found = $diagnosis.firstBrokenLayer -eq $fault.Layer -and $null -ne $fix
    Log "   found: $found (first broken layer: $($diagnosis.firstBrokenLayer); fixes: $((@($diagnosis.fixes) | ForEach-Object command) -join '; '))"

    $exit = $null
    if ($found -and $fault.Answers) {
        Log "   fixing: jumpbag network fix (answering '$($fault.Answers)')"
        # Not $output: PowerShell names ignore case, and that would overwrite the -Output parameter.
        $fixOutput = $fault.Answers | & $JumpBag network fix --packs $Packs --journal $journal 2>&1 | ForEach-Object { "$_" }
        $exit = $LASTEXITCODE
        $fixOutput | ForEach-Object { Log "    $_" }
    }
    elseif ($found) {
        $arguments = @('run', $fix.action) + @($fix.parameters.PSObject.Properties | ForEach-Object { "$($_.Name)=$($_.Value)" }) + @('--yes', '--reason', "network fault test: $name")
        Log "   fixing: agent $($arguments -join ' ')"
        $exit = Invoke-JumpBag $arguments
    }

    $after = Wait-Healthy 60
    $fixed = -not $after.firstBrokenLayer
    if (-not $fixed) {
        Log '   not fixed; cleaning up by hand so the next fault starts from a working network'
        & $fault.Clean
        Wait-Healthy 60 | Out-Null
    }

    $results += [ordered]@{
        fault = $name
        found = $found
        diagnosedLayer = $diagnosis.firstBrokenLayer
        diagnosis = $diagnosis.summary
        fix = if ($fix -and $fault.Answers) { 'jumpbag network fix' } elseif ($fix) { $fix.command } else { $null }
        fixExitCode = $exit
        fixed = $fixed
        after = $after.summary
    }
}

$tested = @($results | Where-Object { -not $_.skipped })
$result = [ordered]@{
    passed = $tested.Count -gt 0 -and @($tested | Where-Object { -not ($_.found -and $_.fixed) }).Count -eq 0
    tested = $tested.Count
    skipped = @($results | Where-Object { $_.skipped }).Count
    faults = $results
}
$result | ConvertTo-Json -Depth 5 | Set-Content -Path (Join-Path $Output 'network-faults-result.json') -Encoding utf8
Log ($result | ConvertTo-Json -Depth 5)
if ($result.passed) { exit 0 } else { exit 1 }
