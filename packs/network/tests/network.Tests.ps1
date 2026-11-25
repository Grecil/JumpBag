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
