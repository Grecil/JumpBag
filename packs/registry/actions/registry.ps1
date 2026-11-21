# Registry editing. The core refuses protected keys before these functions run
# (registry_write_allowed); these functions convert values and restore the saved state.
#
# Value formats, matching what verify compares:
#   String, ExpandString   text as given (ExpandString keeps %VARIABLES% unexpanded)
#   DWord, QWord           decimal numbers only, for example 1 or 4096
#   MultiString            items separated by commas: a,b,c
#   Binary                 bytes as decimal numbers separated by commas: 3,0,0,0

function Resolve-RegistryPath {
    param([string] $Path)

    # Accept HKCU\..., HKEY_CURRENT_USER\... and HKCU:\... alike; PowerShell needs the drive form.
    $resolved = $Path.Trim() -replace '^HKEY_CURRENT_USER\\', 'HKCU:\' -replace '^HKEY_LOCAL_MACHINE\\', 'HKLM:\' -replace '^(HKCU|HKLM)\\', '$1:\'
    return $resolved.TrimEnd('\')
}

function ConvertTo-RegistryValue {
    param([string] $Type, [string] $Value)

    switch ($Type) {
        'String' { return $Value }
        'ExpandString' { return $Value }
        'DWord' {
            if ($Value -notmatch '^-?\d+$') { throw "DWord values must be decimal numbers (got '$Value')." }
            return [int]$Value
        }
        'QWord' {
            if ($Value -notmatch '^-?\d+$') { throw "QWord values must be decimal numbers (got '$Value')." }
            return [long]$Value
        }
        'MultiString' { return [string[]]($Value -split ',') }
        'Binary' {
            if ($Value -notmatch '^\d{1,3}(,\d{1,3})*$') { throw "Binary values are bytes separated by commas, such as 3,0,0,0 (got '$Value')." }
            return [byte[]]($Value -split ',')
        }
        default { throw "Unsupported registry type '$Type'." }
    }
}

function SetValue {
    param([string] $Path, [string] $Name, [string] $Type, [string] $Value)
    $Path = Resolve-RegistryPath -Path $Path

    $data = ConvertTo-RegistryValue -Type $Type -Value $Value
    if (-not (Test-Path -LiteralPath $Path)) { New-Item -Path $Path -Force | Out-Null }
    Set-ItemProperty -LiteralPath $Path -Name $Name -Type $Type -Value $data
}

function DeleteValue {
    param([string] $Path, [string] $Name)
    $Path = Resolve-RegistryPath -Path $Path

    if (-not (Test-Path -LiteralPath $Path)) { throw "Key '$Path' does not exist." }
    Remove-ItemProperty -LiteralPath $Path -Name $Name
}

function ValueExists {
    param([string] $Path, [string] $Name)
    $Path = Resolve-RegistryPath -Path $Path

    if (-not (Test-Path -LiteralPath $Path)) { return $false }
    return $null -ne (Get-ItemProperty -LiteralPath $Path -Name $Name -ErrorAction SilentlyContinue)
}

function RestoreValue {
    param([string] $Path, [string] $Name, [hashtable] $Captured)
    $Path = Resolve-RegistryPath -Path $Path

    if (-not $Captured.KeyExists) {
        # The edit created the key. Remove it again, unless something else was added to it since,
        # in which case only our value goes. (An empty parent key created along the way may remain.)
        if (Test-Path -LiteralPath $Path) {
            $key = Get-Item -LiteralPath $Path
            $otherValues = @($key.Property | Where-Object { $_ -ne $Name })
            if ($otherValues.Count -eq 0 -and $key.SubKeyCount -eq 0) {
                Remove-Item -LiteralPath $Path -Force
            }
            else {
                Remove-ItemProperty -LiteralPath $Path -Name $Name
            }
        }
        return
    }

    if (-not $Captured.ValueExists) {
        Remove-ItemProperty -LiteralPath $Path -Name $Name -ErrorAction SilentlyContinue
        return
    }

    $data = switch ($Captured.Kind) {
        'Binary' { [byte[]]$Captured.Value }
        'MultiString' { [string[]]$Captured.Value }
        'DWord' { [int]$Captured.Value }
        'QWord' { [long]$Captured.Value }
        default { [string]$Captured.Value }
    }
    Set-ItemProperty -LiteralPath $Path -Name $Name -Type $Captured.Kind -Value $data
}
