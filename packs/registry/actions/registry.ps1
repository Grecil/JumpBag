# Registry editing. The core names hazard keys in the plan before these functions run
# (registry_write_allowed, approved with --yes); these functions convert values and restore the saved state.
#
# Value formats, matching what verify compares:
#   String, ExpandString   text as given (ExpandString keeps %VARIABLES% unexpanded)
#   DWord, QWord           decimal numbers only, for example 1 or 4096
#   MultiString            items separated by commas: a,b,c
#   Binary                 bytes as decimal numbers separated by commas: 3,0,0,0

function Resolve-RegistryPath {
    param([string] $Path)

    # Accept HKCU\..., HKEY_CURRENT_USER\... and HKCU:\... alike; PowerShell needs the drive form.
    $resolved = $Path.Trim().Replace('/', '\') -replace '^HKEY_CURRENT_USER\\', 'HKCU:\' -replace '^HKEY_LOCAL_MACHINE\\', 'HKLM:\' -replace '^(HKCU|HKLM)\\', '$1:\'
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
        # in which case only our value goes.
        if (Test-Path -LiteralPath $Path) {
            $key = Get-Item -LiteralPath $Path
            $otherValues = @($key.Property | Where-Object { $_ -ne $Name })
            if ($otherValues.Count -gt 0 -or $key.SubKeyCount -gt 0) {
                Remove-ItemProperty -LiteralPath $Path -Name $Name
                return
            }
            Remove-Item -LiteralPath $Path -Force
        }

        # Then the empty parents created along the way, down to the deepest key that existed before
        # (states saved before that was recorded don't name it; then only the key itself goes).
        if ($null -eq $Captured.existingParent) { return }
        $hive = $Path.Substring(0, $Path.IndexOf(':\') + 2)
        $parent = Split-Path -Parent $Path
        while ($parent.Length -gt ($hive + $Captured.existingParent).Length -and (Test-Path -LiteralPath $parent)) {
            $key = Get-Item -LiteralPath $parent
            if (@($key.Property).Count -gt 0 -or $key.SubKeyCount -gt 0) { return }
            Remove-Item -LiteralPath $parent -Force
            $parent = Split-Path -Parent $parent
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

# ---- ownership of protected keys ------------------------------------------------------------------------------
# Get- and Set-RegistryKeySecurity are JumpBag's: they use the take-ownership and restore privileges, so a saved
# owner such as TrustedInstaller can be put back exactly.

function Test-AdministratorsHaveFullControl {
    param([string] $Path)
    # By SID, never by name: names are translated, and some (NT SERVICE\TrustedInstaller) don't map back everywhere.
    $sid = [System.Security.Principal.SecurityIdentifier]
    $full = [System.Security.AccessControl.RegistryRights]::FullControl
    # From the key itself: Windows PowerShell's Get-Acl -LiteralPath can't find registry keys.
    $acl = (Get-Item -LiteralPath (Resolve-RegistryPath -Path $Path)).GetAccessControl('Owner, Access')
    $owner = $acl.GetOwner($sid).Value
    $rules = $acl.GetAccessRules($true, $true, $sid) | Where-Object {
        $_.AccessControlType -eq 'Allow' -and ($_.RegistryRights -band $full) -eq $full -and $_.IdentityReference.Value -eq 'S-1-5-32-544'
    }
    return ($owner -eq 'S-1-5-32-544') -and [bool] $rules
}

function CanTakeOwnership {
    param([string] $Path)
    $resolved = Resolve-RegistryPath -Path $Path
    if (-not (Test-Path -LiteralPath $resolved)) { throw "Key '$Path' does not exist." }
    if (Test-AdministratorsHaveFullControl -Path $Path) { throw "Administrators already own $Path with full control: nothing to take." }
    return $true
}

function GetKeySecurity {
    param([string] $Path)
    return Get-RegistryKeySecurity -Path $Path
}

function TakeOwnership {
    param([string] $Path)
    Set-RegistryKeySecurity -Path $Path -TakeOwnership
}

function TestOwnedByAdministrators {
    param([string] $Path)
    if (-not (Test-AdministratorsHaveFullControl -Path $Path)) { throw "Administrators don't own $Path with full control." }
    return $true
}

function RestoreKeySecurity {
    param([string] $Path, $Captured)
    Set-RegistryKeySecurity -Path $Path -Sddl $Captured.sddl
}
