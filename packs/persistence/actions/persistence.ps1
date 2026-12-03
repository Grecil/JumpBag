# Cleaning up persistence. Every function saves the values it touches exactly (kind and data), so undo puts each
# back as it was, and a value that wasn't there is removed again.

function Save-Values {
    param([object[]] $Places)
    $saved = @()
    foreach ($place in $Places) {
        $exists = $false; $kind = $null; $value = $null
        if (Test-Path -LiteralPath $place.path) {
            $key = Get-Item -LiteralPath $place.path
            if ($key.GetValueNames() -contains $place.name) {
                $exists = $true
                $kind = "$($key.GetValueKind($place.name))"
                $value = $key.GetValue($place.name, $null, 'DoNotExpandEnvironmentNames')
            }
        }
        $saved += @{ path = $place.path; name = $place.name; exists = $exists; kind = $kind; value = $value }
    }
    return $saved # callers wrap it in @() to count or loop: a single value comes back on its own
}

function Restore-Values {
    param($Captured)
    foreach ($item in $Captured.values) {
        if (-not $item.exists) {
            if (Test-Path -LiteralPath $item.path) { Remove-ItemProperty -LiteralPath $item.path -Name $item.name -ErrorAction SilentlyContinue }
            continue
        }

        if (-not (Test-Path -LiteralPath $item.path)) { New-Item -Path $item.path -Force | Out-Null }
        $data = switch ($item.kind) {
            'DWord' { [int] $item.value }
            'QWord' { [long] $item.value }
            'MultiString' { [string[]] $item.value }
            'Binary' { [byte[]] $item.value }
            default { [string] $item.value }
        }
        Set-ItemProperty -LiteralPath $item.path -Name $item.name -Type $item.kind -Value $data
    }
}

# ---- Winlogon -----------------------------------------------------------------------------------------------

$Winlogon = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
$UserWinlogon = 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Winlogon'

function Get-WindowsUserinit { return "$env:SystemRoot\system32\userinit.exe," }

# The keys are parameters that default to the real ones, so tests pass their own and can never reach these.
function Get-WinlogonPlaces {
    param([string] $Machine = $Winlogon, [string] $User = $UserWinlogon)
    return @(
        @{ path = $Machine; name = 'Shell' },
        @{ path = $Machine; name = 'Userinit' },
        @{ path = $User; name = 'Shell' } # a per-user shell override is another hiding place
    )
}

function Test-WinlogonIsWindows {
    param([string] $Machine = $Winlogon, [string] $User = $UserWinlogon)
    $shell = (Get-ItemProperty -LiteralPath $Machine -Name Shell -ErrorAction SilentlyContinue).Shell
    $userinit = (Get-ItemProperty -LiteralPath $Machine -Name Userinit -ErrorAction SilentlyContinue).Userinit
    $userShell = (Get-ItemProperty -LiteralPath $User -Name Shell -ErrorAction SilentlyContinue).Shell
    return ($shell -ieq 'explorer.exe') -and ($userinit -ieq (Get-WindowsUserinit)) -and ($null -eq $userShell)
}

function CanResetWinlogon {
    param([string] $Machine = $Winlogon, [string] $User = $UserWinlogon)
    if (Test-WinlogonIsWindows -Machine $Machine -User $User) { throw 'Winlogon already starts Windows'' own shell (explorer.exe) and userinit.exe, with no per-user shell: nothing to clean up.' }
    return $true
}

function GetWinlogon {
    param([string] $Machine = $Winlogon, [string] $User = $UserWinlogon)
    return @{ values = @(Save-Values -Places (Get-WinlogonPlaces -Machine $Machine -User $User)) }
}

function ResetWinlogon {
    param([string] $Machine = $Winlogon, [string] $User = $UserWinlogon)
    Set-ItemProperty -LiteralPath $Machine -Name Shell -Type String -Value 'explorer.exe'
    Set-ItemProperty -LiteralPath $Machine -Name Userinit -Type String -Value (Get-WindowsUserinit)
    if (Test-Path -LiteralPath $User) { Remove-ItemProperty -LiteralPath $User -Name Shell -ErrorAction SilentlyContinue }
}

function TestWinlogon {
    param([string] $Machine = $Winlogon, [string] $User = $UserWinlogon)
    if (-not (Test-WinlogonIsWindows -Machine $Machine -User $User)) { throw 'Winlogon still has a shell or startup program that isn''t Windows'' own.' }
    return $true
}

# ---- Image File Execution Options ---------------------------------------------------------------------------

$IfeoRoots = @(
    'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options',
    'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Image File Execution Options'
)

function Get-DebuggerPlaces {
    param([string] $Exe, [string[]] $Roots = $IfeoRoots)
    return @($Roots | ForEach-Object { @{ path = "$_\$Exe"; name = 'Debugger' } })
}

function Assert-ProgramName {
    param([string] $Exe)
    if ($Exe -notmatch '^[A-Za-z0-9_.-]+\.exe$') { throw "'$Exe' isn't a program's file name, such as sethc.exe." }
}

function CanRemoveDebugger {
    param([string] $Exe, [string[]] $Roots = $IfeoRoots)
    Assert-ProgramName -Exe $Exe
    $found = @((Save-Values -Places (Get-DebuggerPlaces -Exe $Exe -Roots $Roots)) | Where-Object { $_.exists })
    if ($found.Count -eq 0) { throw "$Exe has no Debugger set under Image File Execution Options: nothing to remove." }
    return $true
}

function GetDebugger {
    param([string] $Exe, [string[]] $Roots = $IfeoRoots)
    return @{ values = @(Save-Values -Places (Get-DebuggerPlaces -Exe $Exe -Roots $Roots)) }
}

function RemoveDebugger {
    param([string] $Exe, [string[]] $Roots = $IfeoRoots)
    foreach ($place in Get-DebuggerPlaces -Exe $Exe -Roots $Roots) {
        if (Test-Path -LiteralPath $place.path) { Remove-ItemProperty -LiteralPath $place.path -Name Debugger -ErrorAction SilentlyContinue }
    }
}

function TestNoDebugger {
    param([string] $Exe, [string[]] $Roots = $IfeoRoots)
    if (@((Save-Values -Places (Get-DebuggerPlaces -Exe $Exe -Roots $Roots)) | Where-Object { $_.exists }).Count -gt 0) { throw "$Exe still has a Debugger set." }
    return $true
}

# ---- AppInit_DLLs -------------------------------------------------------------------------------------------

$AppInitRoots = @('HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Windows')

function Get-AppInitPlaces {
    param([string[]] $Roots = $AppInitRoots)
    $places = @()
    foreach ($root in $Roots) {
        $places += @{ path = $root; name = 'AppInit_DLLs' }
        $places += @{ path = $root; name = 'LoadAppInit_DLLs' }
    }
    return $places
}

function Test-AppInitIsClear {
    param([string[]] $Roots = $AppInitRoots)
    foreach ($item in @(Save-Values -Places (Get-AppInitPlaces -Roots $Roots))) {
        if ($item.name -eq 'AppInit_DLLs' -and "$($item.value)".Trim().Length -gt 0) { return $false }
        if ($item.name -eq 'LoadAppInit_DLLs' -and $item.exists -and [int] $item.value -ne 0) { return $false }
    }
    return $true
}

function CanClearAppInit {
    param([string[]] $Roots = $AppInitRoots)
    if (Test-AppInitIsClear -Roots $Roots) { throw 'No AppInit_DLLs are set, and loading them is off: nothing to clean up.' }
    return $true
}

function GetAppInit {
    param([string[]] $Roots = $AppInitRoots)
    return @{ values = @(Save-Values -Places (Get-AppInitPlaces -Roots $Roots)) }
}

function ClearAppInit {
    param([string[]] $Roots = $AppInitRoots)
    foreach ($root in $Roots) {
        if (-not (Test-Path -LiteralPath $root)) { continue }
        Set-ItemProperty -LiteralPath $root -Name AppInit_DLLs -Type String -Value ''
        Set-ItemProperty -LiteralPath $root -Name LoadAppInit_DLLs -Type DWord -Value 0
    }
}

function TestAppInitClear {
    param([string[]] $Roots = $AppInitRoots)
    if (-not (Test-AppInitIsClear -Roots $Roots)) { throw 'AppInit_DLLs are still set or still loaded.' }
    return $true
}

function RestoreValues {
    param($Captured)
    Restore-Values -Captured $Captured
}
