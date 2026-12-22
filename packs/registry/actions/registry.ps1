# Deleting registry values, and owning protected keys. The core names hazard keys in the plan before these functions
# run (registry_write_allowed, approved with --yes), and the engine puts back the saved state. The set actions have
# no script: the engine writes their value (set_registry).

function Resolve-RegistryPath {
    param([string] $Path)

    # Accept HKCU\..., HKEY_CURRENT_USER\... and HKCU:\... alike; PowerShell needs the drive form.
    $resolved = $Path.Trim().Replace('/', '\') -replace '^HKEY_CURRENT_USER\\', 'HKCU:\' -replace '^HKEY_LOCAL_MACHINE\\', 'HKLM:\' -replace '^(HKCU|HKLM)\\', '$1:\'
    return $resolved.TrimEnd('\')
}

function Split-RegistryPath {
    param([string] $Path)

    $resolved = Resolve-RegistryPath -Path $Path
    if ($resolved -match '^(HKCU|HKLM):\\?(.*)$') {
        $hive = if ($Matches[1] -eq 'HKCU') { [Microsoft.Win32.RegistryHive]::CurrentUser } else { [Microsoft.Win32.RegistryHive]::LocalMachine }
        return @{ Hive = $hive; SubKey = $Matches[2] }
    }
    throw "Unsupported registry path '$Path'. Use HKCU:\... or HKLM:\..."
}

function Get-RegistryValueName {
    param([string] $Name)

    # .NET RegistryKey uses an empty string for a key's (default) value.
    if ($Name -ieq '(default)') { return '' }
    return $Name
}

function DeleteValue {
    param([string] $Path, [string] $Name)

    $target = Split-RegistryPath -Path $Path
    $valueName = Get-RegistryValueName -Name $Name
    $root = [Microsoft.Win32.RegistryKey]::OpenBaseKey($target.Hive, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $key = $root.OpenSubKey($target.SubKey, $true)
        if ($null -eq $key) { throw "Key '$(Resolve-RegistryPath -Path $Path)' does not exist." }
        try {
            $key.DeleteValue($valueName, $true)
        }
        finally {
            $key.Dispose()
        }
    }
    finally {
        $root.Dispose()
    }
}

function ValueExists {
    param([string] $Path, [string] $Name)

    $target = Split-RegistryPath -Path $Path
    $valueName = Get-RegistryValueName -Name $Name
    $root = [Microsoft.Win32.RegistryKey]::OpenBaseKey($target.Hive, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $key = $root.OpenSubKey($target.SubKey, $false)
        if ($null -eq $key) { return $false }
        try {
            $value = $key.GetValue($valueName, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
            return $null -ne $value
        }
        finally {
            $key.Dispose()
        }
    }
    finally {
        $root.Dispose()
    }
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
    $current = Get-RegistryKeySecurity -Path $Path
    if ($current -and $current.sddl -eq $Captured.sddl) { return }
    Set-RegistryKeySecurity -Path $Path -Sddl $Captured.sddl
}
