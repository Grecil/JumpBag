# Ownership: take a folder from another PC's accounts and give the signed-in user access, saving every
# item's owner and permissions first. The engine's Grant-ItemOwnership does the taking, item by item, and
# Set-ItemSecurity puts the exact owners back on undo. Both use the administrator's take-ownership and
# restore privileges, which icacls doesn't, so they also work on files whose permissions leave administrators out.

$MaxItems = 2000

function Get-MySid {
    $sid = "$(Get-ItemSecurity -CurrentUser)"
    if ($sid -notmatch '^S-1-(5-21|12-1)-') { throw 'Could not read your account''s SID.' }
    return $sid
}

function Assert-Target {
    param([string] $Path)
    $full = $Path.Trim().Trim('"').TrimEnd('\')
    if ($full -notmatch '^[A-Za-z]:\\.+') { throw "Give a full path to a folder or file, not a drive root ('$Path')." }
    if (-not (Test-Path -LiteralPath $full)) { throw "$full doesn't exist." }
    # System folders and other accounts' profiles are hazards: the plan names them (path_change_allowed) and asks first.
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
    # Folders before their contents, so contents that inherit get the new access from their folder.
    foreach ($item in (Get-Items -Full $full)) {
        Grant-ItemOwnership -Path $item.FullName -Sid $me
    }
    return @{ path = $full }
}

function TestTaken {
    param([string] $Path)
    $full = Assert-Target -Path $Path
    $me = Get-MySid
    $items = Get-Items -Full $full
    $left = @($items | Where-Object { -not (Test-ItemOwnership -Path $_.FullName -Sid $me) })
    if ($left.Count -gt 0) { throw "$($left.Count) item(s) aren't yours with full control yet, such as $($left[0].FullName)." }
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
