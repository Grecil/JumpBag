# Pester 5 tests for the network pack's pure helpers. Changing real network settings is left to
# the network fault test in Windows Sandbox (tests/vm/network-faults.ps1).

BeforeAll {
    . "$PSScriptRoot/../actions/network.ps1"
}

Describe 'proxy connection settings' {
    It 'turns off the proxy and setup-script flags and keeps automatic detection' {
        # version, counter, flags 0x0F (direct, proxy, script, detect), then empty strings
        [byte[]] $settings = 0x46, 0, 0, 0, 7, 0, 0, 0, 0x0F, 0, 0, 0, 0, 0, 0, 0
        $direct = ConvertTo-DirectConnection -Settings $settings
        $direct[8] | Should -Be 0x09
    }

    It 'bumps the change counter so Windows notices' {
        [byte[]] $settings = 0x46, 0, 0, 0, 255, 0, 0, 0, 0x03, 0, 0, 0
        (ConvertTo-DirectConnection -Settings $settings)[4] | Should -Be 0
    }
}

Describe 'DNS servers of an adapter' {
    BeforeAll {
        Mock ipconfig.exe { }
        $script:calls = [System.Collections.Generic.List[string]]::new()
        function Set-DnsClientServerAddress {
            param([string] $InterfaceAlias, [string[]] $ServerAddresses, [switch] $ResetServerAddresses)
            $script:calls.Add($(if ($ResetServerAddresses) { "$InterfaceAlias reset" } else { "$InterfaceAlias $($ServerAddresses -join ',')" }))
        }
    }

    It 'clears both lists first, so IPv6 servers set earlier do not stay next to new IPv4 ones' {
        $calls.Clear()
        SetDnsServers -Adapter 'Wi-Fi' -Servers '1.1.1.1', '8.8.8.8'
        $calls | Should -Be @('Wi-Fi reset', 'Wi-Fi 1.1.1.1,8.8.8.8')
    }

    It 'puts back what was there, and nothing when the adapter had no servers of its own' {
        $calls.Clear()
        RestoreDnsServers -Adapter 'Wi-Fi' -Captured @{ exists = $true; static = @('9.9.9.9') }
        RestoreDnsServers -Adapter 'Wi-Fi' -Captured @{ exists = $true; static = @() }
        RestoreDnsServers -Adapter 'Wi-Fi' -Captured @{ exists = $false; static = @() }
        $calls | Should -Be @('Wi-Fi reset', 'Wi-Fi 9.9.9.9', 'Wi-Fi reset')
    }
}

Describe 'firewall rule names' {
    It 'rejects wildcards, which would match many rules' {
        { Test-RuleName -Rule '*' } | Should -Throw
        { Test-RuleName -Rule 'Block?' } | Should -Throw
    }

    It 'accepts an exact rule ID' {
        { Test-RuleName -Rule '{0A1B2C3D-1111-2222-3333-444455556666}' } | Should -Not -Throw
    }
}

Describe 'WinHTTP proxy' {
    It 'counts no setting, or no proxy flag, as direct' {
        Test-WinHttpBlobDirect -Blob $null | Should -BeTrue
        [byte[]] $direct = 0x28, 0, 0, 0, 0, 0, 0, 0, 0x01, 0, 0, 0
        Test-WinHttpBlobDirect -Blob $direct | Should -BeTrue
    }

    It 'sees a proxy server' {
        [byte[]] $proxy = 0x28, 0, 0, 0, 1, 0, 0, 0, 0x03, 0, 0, 0
        Test-WinHttpBlobDirect -Blob $proxy | Should -BeFalse
    }
}
