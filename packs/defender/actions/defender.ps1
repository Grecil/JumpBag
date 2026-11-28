# Microsoft Defender folder exclusions. Reading them needs administrator rights, as changing them does.

function Get-Exclusions {
    $paths = @((Get-MpPreference).ExclusionPath | Where-Object { $_ })
    if ($paths | Where-Object { $_ -like 'N/A*' }) { throw 'Defender exclusions can only be read with administrator rights.' }
    return $paths
}

function Find-Exclusion {
    param([string] $Path)
    $wanted = $Path.TrimEnd('\')
    return Get-Exclusions | Where-Object { $_.TrimEnd('\') -ieq $wanted } | Select-Object -First 1
}

function CanExclude {
    param([string] $Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { throw "$Path isn't a folder." }
    $null = Get-Exclusions # Defender is there, and its exclusions can be read
    return $true
}

function CanRemove {
    param([string] $Path)
    if (-not (Find-Exclusion -Path $Path)) { throw "$Path isn't excluded from Microsoft Defender, so there's nothing to remove." }
    return $true
}

function GetExclusion {
    param([string] $Path)
    $full = if (Test-Path -LiteralPath $Path) { (Resolve-Path -LiteralPath $Path).Path } else { $Path }
    $existing = Find-Exclusion -Path $full
    return @{ path = $full; excluded = [bool] $existing; as = "$existing" }
}

function AddExclusion {
    param([string] $Path)
    $full = (Resolve-Path -LiteralPath $Path).Path
    Add-MpPreference -ExclusionPath $full
}

function RemoveExclusion {
    param([string] $Path)
    $existing = Find-Exclusion -Path $Path
    if (-not $existing) { throw "$Path isn't excluded." }
    Remove-MpPreference -ExclusionPath $existing
}

function TestExcluded {
    param([string] $Path)
    if (-not (Find-Exclusion -Path (Resolve-Path -LiteralPath $Path).Path)) { throw "$Path isn't excluded." }
    return $true
}

function TestNotExcluded {
    param([string] $Path)
    if (Find-Exclusion -Path $Path) { throw "$Path is still excluded." }
    return $true
}

function RestoreExclusion {
    param($Captured)
    $now = Find-Exclusion -Path $Captured.path
    if ($Captured.excluded -and -not $now) { Add-MpPreference -ExclusionPath $Captured.as }
    elseif (-not $Captured.excluded -and $now) { Remove-MpPreference -ExclusionPath $now }
}
