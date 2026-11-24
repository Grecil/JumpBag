# Developer setup: PATH changes through the engine's Edit-PathVariable, which reads and writes the raw
# value (PowerShell's registry cmdlets would expand %variables% into it) and keeps Windows' own folders.

function DedupeUser {
    return (Edit-PathVariable -Scope user -Operation Dedupe)
}

function DedupeMachine {
    return (Edit-PathVariable -Scope machine -Operation Dedupe)
}

function TestUserDeduped {
    return (Edit-PathVariable -Scope user -Operation Dedupe -Test)
}

function TestMachineDeduped {
    return (Edit-PathVariable -Scope machine -Operation Dedupe -Test)
}

function RemoveUser {
    param([string] $Entry)
    return (Edit-PathVariable -Scope user -Operation Remove -Entry $Entry)
}

function RemoveMachine {
    param([string] $Entry)
    return (Edit-PathVariable -Scope machine -Operation Remove -Entry $Entry)
}

function TestUserRemoved {
    param([string] $Entry)
    return (Edit-PathVariable -Scope user -Operation Remove -Entry $Entry -Test)
}

function TestMachineRemoved {
    param([string] $Entry)
    return (Edit-PathVariable -Scope machine -Operation Remove -Entry $Entry -Test)
}

function AddUser {
    param([string] $Entry, [string] $Position = 'end')
    return (Edit-PathVariable -Scope user -Operation Add -Entry $Entry -Position $Position)
}

function TestUserAdded {
    param([string] $Entry, [string] $Position = 'end')
    return (Edit-PathVariable -Scope user -Operation Add -Entry $Entry -Position $Position -Test)
}

function RestoreUserPath {
    param([hashtable] $Captured)
    Edit-PathVariable -Scope user -Operation Restore -Value "$($Captured.value)" -Existed:([bool] $Captured.valueExists)
}

function RestoreMachinePath {
    param([hashtable] $Captured)
    Edit-PathVariable -Scope machine -Operation Restore -Value "$($Captured.value)" -Existed:([bool] $Captured.valueExists)
}
