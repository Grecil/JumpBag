# Ownership: take a folder from another PC's accounts and give the signed-in user access, saving every
# item's owner and permissions first. icacls does the taking; the engine's Set-ItemSecurity puts the exact
# owners back on undo (icacls can't name another PC's accounts).

$MaxItems = 2000

function Get-MySid {
    $sid = "$(Get-ItemSecurity -CurrentUser)"
    if ($sid -notmatch '^S-1-5-21-') { throw 'Could not read your account''s SID.' }
    return $sid
}

function Assert-Target {
    param([string] $Path)
    $full = $Path.Trim().Trim('"').TrimEnd('\')
    if ($full -notmatch '^[A-Za-z]:\\.+') { throw "Give a full path to a folder or file, not a drive root ('$Path')." }
    if (-not (Test-Path -LiteralPath $full)) { throw "$full doesn't exist." }

    $blocked = @($env:SystemRoot, $env:ProgramFiles, ${env:ProgramFiles(x86)}, $env:ProgramData) | Where-Object { $_ }
    foreach ($root in $blocked) {
        if ($full -eq $root -or $full.StartsWith($root + '\', 'OrdinalIgnoreCase')) { throw "$full is a system folder; Windows depends on its permissions." }
    }
    if ($full -match '\\(System Volume Information|\$Recycle\.Bin)(\\|$)') { throw "$full belongs to Windows' own drive housekeeping." }

    # Other people's profiles on this PC stay theirs; old profiles on another drive are fine.
    $usersRoot = Split-Path -Parent $env:USERPROFILE
    if ($full -eq $usersRoot) { throw 'That is the folder holding every profile on this PC.' }
    if ($full.StartsWith($usersRoot + '\', 'OrdinalIgnoreCase') -and -not $full.StartsWith($env:USERPROFILE, 'OrdinalIgnoreCase') -and $full -notmatch '\\Users\\Public(\\|$)') {
        throw "$full is in another account's profile on this PC. Ask that person to share it instead."
    }
    return $full
}

function Get-Items {
    param([string] $Full)
    $items = @(Get-Item -LiteralPath $Full -Force)
    if ((Get-Item -LiteralPath $Full -Force).PSIsContainer) {
        $items += @(Get-ChildItem -LiteralPath $Full -Recurse -Force -ErrorAction Stop)
    }
    return , $items
}

function CanTake {
    param([string] $Path)
    $full = Assert-Target -Path $Path
    try { $items = Get-Items -Full $full }
    catch { throw "Some items in $full can't even be listed as administrator, so their permissions can't be saved for undo: $($_.Exception.Message)" }
    if ($items.Count -gt $MaxItems) { throw "$full holds $($items.Count) items; undo is kept exact up to $MaxItems. Take smaller folders one at a time." }
    return $true
}

function GetSecurity {
    param([string] $Path)
    # Gone entirely (deleted after the change): nothing left to compare. Before a change, CanTake refuses this.
    if (-not (Test-Path -LiteralPath $Path.Trim().Trim('"'))) { return @{ root = $Path; items = @(); compare = 'by-path' } }
    $full = Assert-Target -Path $Path
    $list = @()
    foreach ($item in (Get-Items -Full $full | Sort-Object -Property FullName)) {
        $list += @{ path = "$($item.FullName)"; sddl = "$(Get-ItemSecurity -Path $item.FullName)" }
    }
    # by-path: undo counts as complete when every saved item that still exists is back as it was;
    # files deleted or created since the change aren't part of it.
    return @{ root = $full; items = $list; compare = 'by-path' }
}

function Take {
    param([string] $Path)
    $full = Assert-Target -Path $Path
    $me = Get-MySid
    $owner = (& icacls.exe $full /setowner "*$me" /T /C /Q 2>&1 | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) { throw "Taking ownership failed: $owner" }
    $grant = (& icacls.exe $full /grant "*$($me):(OI)(CI)F" /T /C /Q 2>&1 | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) { throw "Granting access failed: $grant" }
    return @{ path = $full }
}

function TestTaken {
    param([string] $Path)
    $full = Assert-Target -Path $Path
    $me = Get-MySid
    if ("$(Get-ItemSecurity -Path $full)" -notmatch "^O:$me") { throw "$full isn't owned by your account yet." }
    $null = Get-Items -Full $full
    return $true
}

function RestoreSecurity {
    param([hashtable] $Captured)
    # Parents first, so inherited permissions are worked out from restored parents.
    foreach ($item in @($Captured.items | Sort-Object -Property { "$($_.path)".Length })) {
        # A file deleted since the change has nothing to restore.
        if (Test-Path -LiteralPath $item.path) {
            Set-ItemSecurity -Path $item.path -Sddl $item.sddl
        }
    }
}
