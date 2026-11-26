# Demo action: writes a harmless value under HKCU so the pack pipeline can be tested.
#
# Contract (see docs/pack-authoring.md):
#   Apply     receives the action's parameters.
#   Rollback  receives -Captured, the state the engine's capture providers saved before Apply.
#             For registry_value that is @{ KeyExists; ValueExists; Value }.

function Apply {
    param(
        [Parameter(Mandatory)] [string] $Value
    )

    $keyPath = 'HKCU:\Software\JumpBagPlaceholder\Demo'
    if (-not (Test-Path -Path $keyPath)) {
        New-Item -Path $keyPath -Force | Out-Null
    }
    Set-ItemProperty -Path $keyPath -Name 'Flag' -Value $Value
}

function Rollback {
    param(
        [Parameter(Mandatory)] [hashtable] $Captured
    )

    $keyPath = 'HKCU:\Software\JumpBagPlaceholder\Demo'
    if ($Captured.ValueExists) {
        Set-ItemProperty -Path $keyPath -Name 'Flag' -Value $Captured.Value
        return
    }

    if (Test-Path -Path $keyPath) {
        Remove-ItemProperty -Path $keyPath -Name 'Flag' -ErrorAction SilentlyContinue
    }
    if (-not $Captured.KeyExists -and (Test-Path -Path $keyPath)) {
        Remove-Item -Path $keyPath -Recurse -Force
    }
}
