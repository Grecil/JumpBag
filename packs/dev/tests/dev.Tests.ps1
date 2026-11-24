# Pester 5 tests for the dev pack. Its functions only call the engine's Edit-PathVariable, so these check
# that each action calls it with the right scope and operation, using a stand-in. Nothing is changed.

BeforeAll {
    function Edit-PathVariable { param($Scope, $Operation, $Entry, $Position, $Value, [switch] $Existed, [switch] $Test) }
    . "$PSScriptRoot/../actions/dev.ps1"
}

Describe 'PATH actions' {
    It 'dedupes the user PATH' {
        Mock Edit-PathVariable { 'done' }
        DedupeUser | Should -Be 'done'
        Should -Invoke Edit-PathVariable -ParameterFilter { $Scope -eq 'user' -and $Operation -eq 'Dedupe' }
    }

    It 'removes from the machine PATH only in the machine actions' {
        Mock Edit-PathVariable { 'done' }
        RemoveMachine -Entry 'C:\Old\bin' | Out-Null
        Should -Invoke Edit-PathVariable -ParameterFilter { $Scope -eq 'machine' -and $Operation -eq 'Remove' -and $Entry -eq 'C:\Old\bin' }
    }

    It 'restores the captured value and whether it existed' {
        Mock Edit-PathVariable {}
        RestoreUserPath -Captured @{ value = 'C:\a;C:\b'; valueExists = $true }
        Should -Invoke Edit-PathVariable -ParameterFilter { $Operation -eq 'Restore' -and $Value -eq 'C:\a;C:\b' -and $Existed }
    }
}
