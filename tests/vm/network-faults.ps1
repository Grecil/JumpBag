<#
.SYNOPSIS
    Phase 4 acceptance test: plant common network faults one at a time, check that the diagnosis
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
    [Parameter(Mandatory)] [string] $Agent,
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

function Invoke-Agent([string[]] $Arguments) {
    $output = & $Agent @Arguments --packs $Packs --journal $journal 2>&1 | ForEach-Object { "$_" }
    $output | ForEach-Object { Log "    $_" }
    return $LASTEXITCODE
}

function Get-Diagnosis {
    $diagnosis = (& $Agent network diagnose) -join "`n" | ConvertFrom-Json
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
        Plant = {
            Set-DnsClientServerAddress -InterfaceAlias $adapter -ServerAddresses '192.0.2.53'
            Clear-DnsClientCache
        }
        Clean = { Set-DnsClientServerAddress -InterfaceAlias $adapter -ResetServerAddresses }
    }
    'fixed 169.254 address' = @{
        Layer = 'ip'
        Fix = 'network.ip.automatic'
        Plant = {
            Set-NetIPInterface -InterfaceAlias $adapter -AddressFamily IPv4 -Dhcp Disabled
            Get-NetIPAddress -InterfaceAlias $adapter -AddressFamily IPv4 -ErrorAction SilentlyContinue | Remove-NetIPAddress -Confirm:$false
            Get-NetRoute -InterfaceAlias $adapter -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue | Remove-NetRoute -Confirm:$false
            New-NetIPAddress -InterfaceAlias $adapter -IPAddress '169.254.77.77' -PrefixLength 16 | Out-Null
        }
        Clean = {
            Get-NetIPAddress -InterfaceAlias $adapter -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object PrefixOrigin -eq 'Manual' | Remove-NetIPAddress -Confirm:$false
            Set-NetIPInterface -InterfaceAlias $adapter -AddressFamily IPv4 -Dhcp Enabled
        }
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
        Plant = {
            New-NetFirewallRule -Name 'agent-test-block' -DisplayName 'Agent test: block web' -Direction Outbound -Action Block -Protocol TCP -RemotePort 80, 443 | Out-Null
        }
        Clean = { Remove-NetFirewallRule -Name 'agent-test-block' -ErrorAction SilentlyContinue }
    }
}

# ----- run -----

Log '== Waiting for the network'
$start = Wait-Healthy 120
if ($start.firstBrokenLayer) { throw "The network doesn't work before any fault was planted: $($start.summary)" }
$adapter = @($start.adapters | Where-Object primary)[0].name
Log "   adapter: $adapter"

$results = @()
foreach ($name in $faults.Keys) {
    $fault = $faults[$name]
    Log "== $name"
    & $fault.Plant
    Start-Sleep -Seconds 3

    $diagnosis = Get-Diagnosis
    $fix = @($diagnosis.fixes | Where-Object action -eq $fault.Fix)[0]
    $found = $diagnosis.firstBrokenLayer -eq $fault.Layer -and $null -ne $fix
    Log "   found: $found (first broken layer: $($diagnosis.firstBrokenLayer); fixes: $((@($diagnosis.fixes) | ForEach-Object command) -join '; '))"

    $exit = $null
    if ($found) {
        $arguments = @('run', $fix.action) + @($fix.parameters.PSObject.Properties | ForEach-Object { "$($_.Name)=$($_.Value)" }) + @('--yes', '--reason', "network fault test: $name")
        Log "   fixing: agent $($arguments -join ' ')"
        $exit = Invoke-Agent $arguments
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
        fix = if ($fix) { $fix.command } else { $null }
        fixExitCode = $exit
        fixed = $fixed
        after = $after.summary
    }
}

$result = [ordered]@{
    passed = @($results | Where-Object { -not ($_.found -and $_.fixed) }).Count -eq 0
    faults = $results
}
$result | ConvertTo-Json -Depth 5 | Set-Content -Path (Join-Path $Output 'network-faults-result.json') -Encoding utf8
Log ($result | ConvertTo-Json -Depth 5)
if ($result.passed) { exit 0 } else { exit 1 }
