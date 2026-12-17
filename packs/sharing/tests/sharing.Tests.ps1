# Pester 5 tests for the sharing pack's guards. Nothing is changed.

BeforeAll {
    . "$PSScriptRoot/../actions/sharing.ps1"
}

Describe 'Remote Desktop guards' {
    It 'refuses to turn Remote Desktop off from inside a Remote Desktop session' {
        $saved = $env:SESSIONNAME
        try {
            $env:SESSIONNAME = 'RDP-Tcp#3'
            { NotInRemoteSession } | Should -Throw '*cut it*'
            $env:SESSIONNAME = 'Console'
            NotInRemoteSession | Should -BeTrue
        }
        finally { $env:SESSIONNAME = $saved }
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
