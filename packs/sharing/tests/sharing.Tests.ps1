# Pester 5 tests for the sharing pack's guards. Nothing is changed.

BeforeAll {
    function Get-SessionProtocolType { 0 } # JumpBag's own, only there in its engine
    . "$PSScriptRoot/../actions/sharing.ps1"
}

Describe 'Remote Desktop guards' {
    It 'refuses to turn Remote Desktop off from inside a Remote Desktop session' {
        $saved = $env:SESSIONNAME
        try {
            $env:SESSIONNAME = 'RDP-Tcp#3'
            { NotInRemoteSession } | Should -Throw '*cut it*'
            $env:SESSIONNAME = 'Console'
            Mock Get-SessionProtocolType { 0 }
            NotInRemoteSession | Should -BeTrue
        }
        finally { $env:SESSIONNAME = $saved }
    }

    It 'refuses when the session protocol type is RDP even if SESSIONNAME is missing or Console' {
        $saved = $env:SESSIONNAME
        try {
            Mock Get-SessionProtocolType { 2 }
            $env:SESSIONNAME = 'Console'
            { NotInRemoteSession } | Should -Throw '*cut it*'
            $env:SESSIONNAME = ''
            { NotInRemoteSession } | Should -Throw '*cut it*'
        }
        finally { $env:SESSIONNAME = $saved }
    }

    It 'says that a policy decides, instead of changing a switch that Windows ignores' {
        Mock Get-RdpPolicy { if ($Name -eq 'fDenyTSConnections') { 0 } }
        { NoPolicyKeepsRdpOn } | Should -Throw '*policy keeps Remote Desktop on*'
        NoPolicyKeepsRdpOff | Should -BeTrue

        Mock Get-RdpPolicy { if ($Name -eq 'fDenyTSConnections') { 1 } }
        NoPolicyKeepsRdpOn | Should -BeTrue
        { NoPolicyKeepsRdpOff } | Should -Throw '*policy keeps Remote Desktop off*'

        Mock Get-RdpPolicy { if ($Name -eq 'UserAuthentication') { 0 } }
        NoPolicyKeepsRdpOn | Should -BeTrue
        { NoPolicyKeepsRdpOff } | Should -Throw '*Network Level Authentication*'

        Mock Get-RdpPolicy { $null }
        NoPolicyKeepsRdpOn | Should -BeTrue
        NoPolicyKeepsRdpOff | Should -BeTrue
    }

    It 'fails TestRdpOff when a Remote Desktop firewall rule is still enabled' {
        Mock GetRdp {
            @{
                denied = 1
                nla = 1
                rules = @(
                    @{ name = 'RemoteDesktop-UserMode-In-TCP'; enabled = 'True'; profile = 'Private' },
                    @{ name = 'RemoteDesktop-UserMode-In-UDP'; enabled = 'False'; profile = 'Private' }
                )
            }
        }
        TestRdpOff | Should -BeFalse
    }

    It 'passes TestRdpOff when RDP is denied and both firewall rules are disabled' {
        Mock GetRdp {
            @{
                denied = 1
                nla = 1
                rules = @(
                    @{ name = 'RemoteDesktop-UserMode-In-TCP'; enabled = 'False'; profile = 'Private' },
                    @{ name = 'RemoteDesktop-UserMode-In-UDP'; enabled = 'False'; profile = 'Private' }
                )
            }
        }
        TestRdpOff | Should -BeTrue
    }
}

Describe 'Discovery delayed auto-start' {
    It 'captures and restores delayed auto-start on FDResPub' {
        Mock Get-PrivateRules { @() }
        Mock Get-CimInstance { [pscustomobject] @{ StartMode = 'Auto'; DelayedAutoStart = $true } }
        $captured = GetDiscovery
        $captured.startMode | Should -Be 'Auto'
        $captured.delayedAutoStart | Should -BeTrue

        $script:scArgs = @()
        Mock Get-CimInstance { [pscustomobject] @{ StartMode = 'Auto'; DelayedAutoStart = $false } }
        Mock Restore-RuleStates { }
        function sc.exe { $script:scArgs = $args; $global:LASTEXITCODE = 0 }
        RestoreDiscovery -Captured $captured
        $script:scArgs | Should -Be @('config', 'FDResPub', 'start=', 'delayed-auto')
    }
}

Describe 'Firewall rule states' {
    It 'says so when Windows has no rules for Private networks' {
        Mock Get-NetFirewallRule { [pscustomobject]@{ Name = 'a'; Enabled = 'False'; Profile = 'Any' } }
        { HasDiscoveryRules } | Should -Throw '*no network discovery firewall rules for Private networks*'
        { HasFileSharingRules } | Should -Throw '*no file and printer sharing firewall rules for Private networks*'

        Mock Get-NetFirewallRule { [pscustomobject]@{ Name = 'a'; Enabled = 'False'; Profile = 'Private, Public' } }
        HasDiscoveryRules | Should -BeTrue
        HasFileSharingRules | Should -BeTrue
    }

    It 'saves rules sorted by name so captures compare equal' {
        $rules = @([pscustomobject]@{ Name = 'b'; Enabled = 'True'; Profile = 'Private' }, [pscustomobject]@{ Name = 'a'; Enabled = 'False'; Profile = 'Domain, Private' })
        $states = Get-RuleStates -Rules $rules
        $states[0].name | Should -Be 'a'
        $states[0].profile | Should -Be 'Domain, Private'
    }
}
