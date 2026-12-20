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

function ConvertTo-RegistryInt32 {
    param($Value)

    $parsed = [long]::Parse("$Value", [Globalization.NumberStyles]::AllowLeadingSign, [Globalization.CultureInfo]::InvariantCulture)
    return [BitConverter]::ToInt32([BitConverter]::GetBytes($parsed), 0)
}

function ConvertTo-RegistryValue {
    param([string] $Type, [string] $Value)

    switch ($Type) {
        'String' { return $Value }
        'ExpandString' { return $Value }
        'DWord' {
            if ($Value -notmatch '^-?[0-9]+$') { throw "DWord values must be decimal numbers (got '$Value')." }
            return [int]::Parse($Value, [Globalization.NumberStyles]::AllowLeadingSign, [Globalization.CultureInfo]::InvariantCulture)
        }
        'QWord' {
            if ($Value -notmatch '^-?[0-9]+$') { throw "QWord values must be decimal numbers (got '$Value')." }
            return [long]::Parse($Value, [Globalization.NumberStyles]::AllowLeadingSign, [Globalization.CultureInfo]::InvariantCulture)
        }
        'MultiString' { return [string[]]($Value -split ',') }
        'Binary' {
            if ($Value -notmatch '^[0-9]{1,3}(,[0-9]{1,3})*$') { throw "Binary values are bytes separated by commas, such as 3,0,0,0 (got '$Value')." }
            return [byte[]]@($Value -split ',' | ForEach-Object { [byte]::Parse($_, [Globalization.CultureInfo]::InvariantCulture) })
        }
        default { throw "Unsupported registry type '$Type'." }
    }
}

function Set-TypedRegistryValue {
    param([Microsoft.Win32.RegistryKey] $Key, [string] $ValueName, [Microsoft.Win32.RegistryValueKind] $Kind, $Value)

    # Bind to strongly typed locals so PowerShell never unwraps byte[] or string[] to object[] or a scalar.
    switch ($Kind) {
        ([Microsoft.Win32.RegistryValueKind]::Binary) {
            [byte[]]$bytes = New-Object byte[] 0
            if ($null -ne $Value -and @($Value).Count -gt 0) { $bytes = @($Value) }
            $Key.SetValue($ValueName, $bytes, $Kind)
        }
        ([Microsoft.Win32.RegistryValueKind]::None) {
            [byte[]]$bytes = New-Object byte[] 0
            if ($null -ne $Value -and @($Value).Count -gt 0) { $bytes = @($Value) }
            $Key.SetValue($ValueName, $bytes, $Kind)
        }
        ([Microsoft.Win32.RegistryValueKind]::MultiString) {
            [string[]]$lines = New-Object string[] 0
            if ($null -ne $Value -and @($Value).Count -gt 0) { $lines = @($Value) }
            $Key.SetValue($ValueName, $lines, $Kind)
        }
        ([Microsoft.Win32.RegistryValueKind]::DWord) {
            $Key.SetValue($ValueName, (ConvertTo-RegistryInt32 $Value), $Kind)
        }
        ([Microsoft.Win32.RegistryValueKind]::QWord) {
            [long]$number = [long]::Parse("$Value", [Globalization.NumberStyles]::AllowLeadingSign, [Globalization.CultureInfo]::InvariantCulture)
            $Key.SetValue($ValueName, $number, $Kind)
        }
        ([Microsoft.Win32.RegistryValueKind]::String) {
            $Key.SetValue($ValueName, [string]$Value, $Kind)
        }
        ([Microsoft.Win32.RegistryValueKind]::ExpandString) {
            $Key.SetValue($ValueName, [string]$Value, $Kind)
        }
        default {
            throw "Can't write registry value type '$Kind'."
        }
    }
}

function SetValue {
    param([string] $Path, [string] $Name, [string] $Type, [string] $Value)

    $target = Split-RegistryPath -Path $Path
    $valueName = Get-RegistryValueName -Name $Name
    $data = ConvertTo-RegistryValue -Type $Type -Value $Value
    $kind = [Enum]::Parse([Microsoft.Win32.RegistryValueKind], $Type)
    $root = [Microsoft.Win32.RegistryKey]::OpenBaseKey($target.Hive, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $key = $root.CreateSubKey($target.SubKey, $true)
        try {
            Set-TypedRegistryValue -Key $key -ValueName $valueName -Kind $kind -Value $data
        }
        finally {
            $key.Dispose()
        }
    }
    finally {
        $root.Dispose()
    }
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

# The empty keys that the edit created, up to the deepest one that existed before.
function Remove-CreatedKeys {
    param([Microsoft.Win32.RegistryKey] $Root, [string] $SubKey, [string] $ExistingParent)

    $current = $SubKey
    while ($current.Length -gt $ExistingParent.Length) {
        $check = $Root.OpenSubKey($current, $false)
        if ($null -ne $check) {
            try {
                if ($check.ValueCount -gt 0 -or $check.SubKeyCount -gt 0) { return }
            }
            finally {
                $check.Dispose()
            }
        }
        $Root.DeleteSubKey($current, $false)
        $cut = $current.LastIndexOf('\')
        if ($cut -le 0) { return }
        $current = $current.Substring(0, $cut)
    }
}

function RestoreValue {
    param([string] $Path, [string] $Name, [hashtable] $Captured)

    $target = Split-RegistryPath -Path $Path
    $valueName = Get-RegistryValueName -Name $Name
    $root = [Microsoft.Win32.RegistryKey]::OpenBaseKey($target.Hive, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        if (-not $Captured.KeyExists) {
            $key = $root.OpenSubKey($target.SubKey, $true)
            if ($null -ne $key) {
                try {
                    $otherValues = @($key.GetValueNames() | Where-Object { $_ -ne $valueName })
                    if ($otherValues.Count -gt 0 -or $key.SubKeyCount -gt 0) {
                        $key.DeleteValue($valueName, $false)
                        return
                    }
                }
                finally {
                    $key.Dispose()
                }
                $root.DeleteSubKey($target.SubKey, $false)
            }
            # Older saved states don't record existingParent; then only the key itself is removed.
            if ($null -ne $Captured.existingParent) {
                Remove-CreatedKeys -Root $root -SubKey $target.SubKey -ExistingParent $Captured.existingParent
            }
            return
        }

        if (-not $Captured.ValueExists) {
            $key = $root.OpenSubKey($target.SubKey, $true)
            if ($null -ne $key) {
                try {
                    $key.DeleteValue($valueName, $false)
                }
                finally {
                    $key.Dispose()
                }
            }
            return
        }

        if ($Captured.Kind -notin @('Binary', 'None', 'MultiString', 'DWord', 'QWord', 'String', 'ExpandString')) {
            throw "Can't restore registry value type '$($Captured.Kind)'."
        }
        $kind = [Enum]::Parse([Microsoft.Win32.RegistryValueKind], $Captured.Kind)
        $writeKey = $root.CreateSubKey($target.SubKey, $true)
        try {
            Set-TypedRegistryValue -Key $writeKey -ValueName $valueName -Kind $kind -Value $Captured.Value
        }
        finally {
            $writeKey.Dispose()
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
