# Startup items: enable or disable entries through StartupApproved, as Task Manager does.
#
# StartupApproved holds a 12-byte value per entry. The first byte is even when the entry is
# enabled (02) and odd when it is disabled (03). A missing value means enabled.
# Lists: Run (registry Run key), Run32 (32-bit Run key, all users only), StartupFolder (shortcuts).

function Get-ApprovedKey {
    param([string] $Root, [string] $List)
    return "$Root\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\$List"
}

function Test-StartupEntry {
    param([string] $Root, [string] $Name, [string] $List)

    if ($List -eq 'StartupFolder') {
        $folder = if ($Root -eq 'HKCU:') { "$env:APPDATA\Microsoft\Windows\Start Menu\Programs\Startup" } else { "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\StartUp" }
        return Test-Path -LiteralPath (Join-Path -Path $folder -ChildPath $Name)
    }

    $run = if ($List -eq 'Run32') { "$Root\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run" } else { "$Root\Software\Microsoft\Windows\CurrentVersion\Run" }
    if (-not (Test-Path -LiteralPath $run)) { return $false }
    return $null -ne (Get-ItemProperty -LiteralPath $run -Name $Name -ErrorAction SilentlyContinue)
}

function Set-StartupApproved {
    param([string] $Root, [string] $Name, [string] $List, [bool] $Enabled)

    $key = Get-ApprovedKey -Root $Root -List $List
    if (-not (Test-Path -LiteralPath $key)) { New-Item -Path $key -Force | Out-Null }
    $flag = if ($Enabled) { 2 } else { 3 }
    Set-ItemProperty -LiteralPath $key -Name $Name -Type Binary -Value ([byte[]]($flag, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0))
}

function Restore-StartupApproved {
    param([string] $Root, [string] $Name, [string] $List, [hashtable] $Captured)

    $key = Get-ApprovedKey -Root $Root -List $List
    if ($Captured.ValueExists) {
        Set-ItemProperty -LiteralPath $key -Name $Name -Type Binary -Value ([byte[]]$Captured.Value)
    }
    elseif (Test-Path -LiteralPath $key) {
        Remove-ItemProperty -LiteralPath $key -Name $Name -ErrorAction SilentlyContinue
    }
}

# Entry points named in the manifests.

function UserItemExists { param([string] $Name, [string] $List) return Test-StartupEntry -Root 'HKCU:' -Name $Name -List $List }
function MachineItemExists { param([string] $Name, [string] $List) return Test-StartupEntry -Root 'HKLM:' -Name $Name -List $List }

function DisableUserItem { param([string] $Name, [string] $List) Set-StartupApproved -Root 'HKCU:' -Name $Name -List $List -Enabled $false }
function EnableUserItem { param([string] $Name, [string] $List) Set-StartupApproved -Root 'HKCU:' -Name $Name -List $List -Enabled $true }
function DisableMachineItem { param([string] $Name, [string] $List) Set-StartupApproved -Root 'HKLM:' -Name $Name -List $List -Enabled $false }
function EnableMachineItem { param([string] $Name, [string] $List) Set-StartupApproved -Root 'HKLM:' -Name $Name -List $List -Enabled $true }

function RestoreUserItem { param([string] $Name, [string] $List, [hashtable] $Captured) Restore-StartupApproved -Root 'HKCU:' -Name $Name -List $List -Captured $Captured }
function RestoreMachineItem { param([string] $Name, [string] $List, [hashtable] $Captured) Restore-StartupApproved -Root 'HKLM:' -Name $Name -List $List -Captured $Captured }
