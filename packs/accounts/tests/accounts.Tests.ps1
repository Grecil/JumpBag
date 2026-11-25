# Pester 5 tests for the accounts pack's guards. Nothing is changed.

BeforeAll {
    . "$PSScriptRoot/../actions/accounts.ps1"
}

Describe 'Account names' {
    It 'refuses names that could break out of a WMI filter or a command line' {
        { Get-Account -Name "x' OR Name<>'" } | Should -Throw "*isn't a local account name*"
        { Get-Account -Name 'a/b' } | Should -Throw "*isn't a local account name*"
    }
}

Describe 'Revoking' {
    It 'never demotes the signed-in account' {
        Mock Get-Account { [pscustomobject]@{ Name = $env:USERNAME; SID = 'S-1-5-21-1-2-3-1001'; Disabled = $false } }
        { CanRevoke -Name $env:USERNAME } | Should -Throw '*signed in with*'
    }
}
