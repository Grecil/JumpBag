# Storage cleanup. These actions delete data, so each one guards what it touches.

# What a clear leaves for its check, which runs in the same session: files newer than this don't count, nor do
# files a program held.
$script:ClearCutoffUtc = $null
$script:HeldFiles = @{}
$script:DeniedFolders = @()

function Assert-UserTempFolder {
    param([string] $Path)

    # Only ever the per-user temp folder, never a drive root, the profile or Windows.
    if ([string]::IsNullOrWhiteSpace($Path)) { throw 'The temp folder is not set.' }
    $full = $Path.TrimEnd('\')
    if ($full -notmatch '\\AppData\\Local\\Temp$') { throw "Refusing to clean '$full': it is not a user temp folder (...\AppData\Local\Temp)." }
    if (-not (Test-Path -LiteralPath $full -PathType Container)) { throw "Temp folder '$full' does not exist." }
    return $full
}

# Files not changed since the cutoff. Both creation and write times count, in UTC, so unpacked files that keep old dates stay.
# Folders that Windows denies access to are left out here, and Assert-NothingLeft reports them from $script:DeniedFolders.
function Get-OldFiles {
    param([string] $Folder, [datetime] $CutoffUtc)
    Get-ChildItem -LiteralPath $Folder -Recurse -Force -File -ErrorAction SilentlyContinue -ErrorVariable errors |
        Where-Object { $_.CreationTimeUtc -lt $CutoffUtc -and $_.LastWriteTimeUtc -lt $CutoffUtc }
    $script:DeniedFolders = @($errors | Where-Object { $_.Exception -is [UnauthorizedAccessException] } | ForEach-Object { $_.TargetObject })
}

# Deletes a folder's files (only those older than the cutoff, when one is given), then the folders left empty.
# Files a running program holds are skipped. -Force also removes read-only ones, as in Go's module cache.
function Clear-Folder {
    param([string] $Folder, [datetime] $CutoffUtc = [datetime]::MaxValue)
    $deleted = 0; $freed = [long]0; $skipped = 0
    foreach ($file in @(Get-OldFiles -Folder $Folder -CutoffUtc $CutoffUtc)) {
        $size = $file.Length
        Remove-Item -LiteralPath $file.FullName -Force -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $file.FullName) {
            $skipped++
            if (-not (Get-LeftReason -File $file)) { $script:HeldFiles[$file.FullName] = $true }
        }
        else { $deleted++; $freed += $size }
    }
    # Deepest first.
    foreach ($dir in @(Get-ChildItem -LiteralPath $Folder -Recurse -Force -Directory -ErrorAction SilentlyContinue | Sort-Object -Property { $_.FullName.Length } -Descending)) {
        if (-not (Get-ChildItem -LiteralPath $dir.FullName -Force -ErrorAction SilentlyContinue | Select-Object -First 1)) {
            Remove-Item -LiteralPath $dir.FullName -Force -ErrorAction SilentlyContinue
        }
    }
    return @{ deleted = $deleted; freed = $freed; skipped = $skipped }
}

# Why a file that is still there counts as left, or nothing when it's gone or a program holds it. Asks for write
# access, because a program that runs from a file, or has loaded it, blocks only that. A read-only file refuses it
# too, so that mark is lifted meanwhile.
function Get-LeftReason {
    param([IO.FileInfo] $File)
    $readOnly = $File.IsReadOnly
    try {
        if ($readOnly) { $File.IsReadOnly = $false }
        [IO.File]::Open($File.FullName, 'Open', 'ReadWrite', 'None').Dispose()
        return 'although no program holds them'
    }
    catch {
        $code = $_.Exception.GetBaseException().HResult -band 0xFFFF
        if ($code -in 2, 3, 32, 33) { return } # 2 and 3: it's gone. 32 and 33: a program holds it.
        if ($code -eq 5) { return 'and Windows denies access to them' }
        return "and opening them fails with error $code"
    }
    finally {
        if ($readOnly) { try { $File.IsReadOnly = $true } catch { } }
    }
}

# Throws when a file that should be gone is still there and no program holds it, or held it during the clear.
function Assert-NothingLeft {
    param([string[]] $Folders, [datetime] $CutoffUtc = [datetime]::MaxValue)
    $left = @{}
    $denied = @()
    foreach ($folder in $Folders) {
        foreach ($file in @(Get-OldFiles -Folder $folder -CutoffUtc $CutoffUtc)) {
            if ($script:HeldFiles[$file.FullName]) { continue }
            $reason = Get-LeftReason -File $file
            if ($reason) { $left[$reason] += @($file.FullName) }
        }
        $denied += $script:DeniedFolders
    }
    if ($denied.Count -gt 0) {
        throw "$($denied.Count) folder(s) weren't checked, because Windows denies access to them, such as $($denied[0])."
    }
    if ($left.Count -gt 0) {
        throw (@($left.Keys | ForEach-Object { "$(@($left[$_]).Count) file(s) weren't deleted $_, such as $(@($left[$_])[0])." }) -join ' ')
    }
    return $true
}

# A cache clear removes files of any age. The check counts only those from before it started.
function Assert-CacheCleared {
    param([string[]] $Folders)
    $cutoff = if ($script:ClearCutoffUtc) { $script:ClearCutoffUtc } else { [datetime]::MaxValue }
    return Assert-NothingLeft -Folders $Folders -CutoffUtc $cutoff
}

function Get-TempCutoff {
    param([int] $Hours)
    # Operators and cmdlets only, so the function reads the same in any PowerShell.
    if ($Hours -lt 1) { $Hours = 1 }
    return (Get-Date).ToUniversalTime() - (New-TimeSpan -Hours $Hours)
}

function ClearUserTemp {
    param(
        [int] $Older_Than_Hours = 24,
        # Not a manifest parameter: tests use it to point at a scratch folder.
        [string] $Path = $env:TEMP
    )

    $folder = Assert-UserTempFolder -Path $Path
    $script:ClearCutoffUtc = Get-TempCutoff -Hours $Older_Than_Hours
    $cleared = Clear-Folder -Folder $folder -CutoffUtc $script:ClearCutoffUtc
    return @{ filesDeleted = $cleared.deleted; bytesFreed = $cleared.freed; filesInUseSkipped = $cleared.skipped; olderThanHours = $Older_Than_Hours }
}

function TestTempCleared {
    param([int] $Older_Than_Hours = 24, [string] $Path = $env:TEMP)
    $folder = Assert-UserTempFolder -Path $Path
    # The clear's own cutoff, so files that turned old while it ran don't count.
    $cutoff = if ($script:ClearCutoffUtc) { $script:ClearCutoffUtc } else { Get-TempCutoff -Hours $Older_Than_Hours }
    return Assert-NothingLeft -Folders $folder -CutoffUtc $cutoff
}

function EmptyRecycleBin {
    Clear-RecycleBin -Force -ErrorAction SilentlyContinue
    return @{ emptied = $true }
}

# ----- developer caches -----

# Each cache is a fixed folder under the user profile; the action's parameter only picks a name.
function Resolve-DevCache {
    param([string] $Cache)
    $local = $env:LOCALAPPDATA
    $profileDir = $env:USERPROFILE
    $folder = switch ($Cache) {
        'npm' { Join-Path $local 'npm-cache' }
        'pip' { Join-Path $local 'pip\Cache' }
        'nuget' { Join-Path $profileDir '.nuget\packages' }
        'gradle' { Join-Path $profileDir '.gradle\caches' }
        'maven' { Join-Path $profileDir '.m2\repository' }
        'cargo' { Join-Path $profileDir '.cargo\registry' }
        'go' { Join-Path $profileDir 'go\pkg\mod' }
        'yarn' { Join-Path $local 'Yarn\Cache' }
        'pnpm' { Join-Path $local 'pnpm\store' }
        default { throw "Unknown developer cache '$Cache'." }
    }
    if (-not $profileDir -or -not $folder.StartsWith($profileDir + '\', 'OrdinalIgnoreCase')) {
        throw "Refusing to clean '$folder': developer caches live under the user profile."
    }
    return $folder
}

function ClearDevCache {
    param([string] $Cache)
    $folder = Resolve-DevCache -Cache $Cache
    $script:ClearCutoffUtc = (Get-Date).ToUniversalTime()
    if (-not (Test-Path -LiteralPath $folder -PathType Container)) {
        return @{ cache = $Cache; folder = $folder; bytesFreed = 0; note = 'nothing there' }
    }

    $cleared = Clear-Folder -Folder $folder
    return @{ cache = $Cache; folder = $folder; bytesFreed = $cleared.freed; filesInUseSkipped = $cleared.skipped }
}

function TestDevCacheCleared {
    param([string] $Cache)
    return Assert-CacheCleared -Folders (Resolve-DevCache -Cache $Cache)
}

# Its own action: the folder also holds packages that the person built, so it asks first.
function ClearMavenCache {
    return ClearDevCache -Cache 'maven'
}

function TestMavenCacheCleared {
    return TestDevCacheCleared -Cache 'maven'
}

# ----- Windows' Disk Cleanup categories -----

$CleanupKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches'

function RunDiskCleanup {
    param([string] $Category)
    $key = "$CleanupKey\$Category"
    if (-not (Test-Path -LiteralPath $key)) { throw "Disk Cleanup has no '$Category' category on this PC." }

    $drive = Get-PSDrive -Name $env:SystemDrive.Substring(0, 1)
    $before = $drive.Free
    # cleanmgr /sagerun:N cleans the categories whose StateFlagsN is 2; 4242 is ours and is removed afterwards.
    New-ItemProperty -LiteralPath $key -Name StateFlags4242 -Value 2 -PropertyType DWord -Force | Out-Null
    try {
        & cleanmgr.exe /sagerun:4242 | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Disk Cleanup (cleanmgr) exited with code $LASTEXITCODE." }
    }
    finally {
        Remove-ItemProperty -LiteralPath $key -Name StateFlags4242 -ErrorAction SilentlyContinue
    }
    $after = (Get-PSDrive -Name $env:SystemDrive.Substring(0, 1)).Free
    $freed = $after - $before
    if ($freed -lt 0) { $freed = 0 }
    return @{ category = $Category; bytesFreed = $freed }
}

function TestCleanupFlagRemoved {
    param([string] $Category)
    $value = (Get-ItemProperty -LiteralPath "$CleanupKey\$Category" -ErrorAction SilentlyContinue).StateFlags4242
    return $null -eq $value
}

# ----- one file or folder: to the Recycle Bin and back, or deleted for good -----

function Get-DeleteTarget {
    param([string] $Path)
    $full = [IO.Path]::GetFullPath([Environment]::ExpandEnvironmentVariables($Path.Trim().Trim('"')))
    if ($full -ne [IO.Path]::GetPathRoot($full)) { $full = $full.TrimEnd('\') }
    if ($full -eq [IO.Path]::GetPathRoot($full)) { throw "Refusing '$full': a whole drive isn't deleted this way." }
    if (-not (Test-Path -LiteralPath $full)) { throw "'$full' doesn't exist." }
    return $full
}

function Format-Size {
    param([long] $Bytes)
    if ($Bytes -ge 1GB) { return '{0:N1} GB' -f ($Bytes / 1GB) }
    if ($Bytes -ge 1MB) { return '{0:N0} MB' -f [math]::Ceiling($Bytes / 1MB) }
    return '{0:N0} KB' -f [math]::Ceiling($Bytes / 1KB)
}

# Bytes and files of a file or folder; links inside aren't followed, as Explorer doesn't.
function Measure-Item {
    param([string] $Path)
    $item = Get-Item -LiteralPath $Path -Force
    # A link itself: deleting or recycling it leaves what it points to.
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { return @{ bytes = [long]0; files = 1 } }
    if (-not $item.PSIsContainer) { return @{ bytes = [long]$item.Length; files = 1 } }
    $bytes = [long]0; $files = 0
    $pending = New-Object 'Collections.Generic.Stack[IO.DirectoryInfo]'
    $pending.Push([IO.DirectoryInfo]$item.FullName)
    while ($pending.Count -gt 0) {
        try { $entries = $pending.Pop().GetFileSystemInfos() } catch { continue }
        foreach ($entry in $entries) {
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
            if ($entry -is [IO.DirectoryInfo]) { $pending.Push($entry) } else { $bytes += $entry.Length; $files++ }
        }
    }
    return @{ bytes = $bytes; files = $files }
}

# This account's Recycle Bin folder on the item's drive. Removable and network drives have none.
function Get-RecycleBinFolder {
    param([string] $Path)
    $root = [IO.Path]::GetPathRoot($Path)
    if ($root -notmatch '^[A-Za-z]:\\$' -or ([IO.DriveInfo]::new($root)).DriveType -ne 'Fixed') {
        throw "$root has no Recycle Bin (a removable or network drive): what's deleted there is gone for good. storage.files.delete deletes it, with your yes."
    }
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $bin = Join-Path $root "`$Recycle.Bin\$sid"
    if (-not (Test-Path -LiteralPath $bin -PathType Container)) {
        throw "Your Recycle Bin on $root isn't set up yet: delete any small file on $root in Explorer once, then try again."
    }
    return $bin
}

# How much the drive's Recycle Bin keeps. Windows deletes anything bigger for good instead.
function Get-RecycleBinLimit {
    param([string] $Path)
    $root = [IO.Path]::GetPathRoot($Path)
    $volume = Get-CimInstance -ClassName Win32_Volume -Filter "DriveLetter='$($root.Substring(0, 2))'"
    if ("$($volume.DeviceID)" -notmatch '\{[0-9A-Fa-f-]+\}') { throw "Couldn't tell which volume $root is." }
    $settings = Get-ItemProperty -LiteralPath "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\$($Matches[0])" -ErrorAction SilentlyContinue
    if ($settings.NukeOnDelete -eq 1) {
        throw "The Recycle Bin on $root is set to delete files right away (its Properties). storage.files.delete deletes for good, with your yes."
    }
    if ($settings.MaxCapacity) { return [long]$settings.MaxCapacity * 1MB }
    return [long]($volume.Capacity * 0.05) # Windows' default is about 5% of the drive
}

function Read-RecycleIndex {
    param([string] $Index)
    $bytes = [IO.File]::ReadAllBytes($Index)
    if ($bytes.Length -lt 28 -or [BitConverter]::ToInt64($bytes, 0) -ne 2) { return $null }
    $length = [BitConverter]::ToInt32($bytes, 24)
    if ($length -lt 1 -or 28 + ($length - 1) * 2 -gt $bytes.Length) { return $null } # damaged or not Windows'
    return @{
        original = [Text.Encoding]::Unicode.GetString($bytes, 28, ($length - 1) * 2)
        deleted = [BitConverter]::ToInt64($bytes, 16)
        data = Join-Path (Split-Path $Index) ('$R' + (Split-Path $Index -Leaf).Substring(2))
    }
}

# Windows' index for an item in the Recycle Bin (version 2): its size, when it was deleted, and where it was.
function Write-RecycleIndex {
    param([string] $Index, [string] $Original, [long] $Bytes)
    $stream = [IO.MemoryStream]::new()
    $writer = [IO.BinaryWriter]::new($stream)
    $writer.Write([long]2)
    $writer.Write([long]$Bytes)
    $writer.Write([DateTime]::UtcNow.ToFileTimeUtc())
    $writer.Write([int]($Original.Length + 1))
    $writer.Write([Text.Encoding]::Unicode.GetBytes($Original + [char]0))
    $writer.Flush()
    [IO.File]::WriteAllBytes($Index, $stream.ToArray())
}

# The newest item in the Recycle Bin that came from this path, or null.
function Find-Recycled {
    param([string] $Path)
    $bin = Get-RecycleBinFolder -Path $Path
    Get-ChildItem -LiteralPath $bin -Force -Filter '$I*' -ErrorAction SilentlyContinue |
        ForEach-Object { Read-RecycleIndex -Index $_.FullName } |
        Where-Object { $_ -and $_.original -eq $Path -and (Test-Path -LiteralPath $_.data) } |
        Sort-Object -Property { $_.deleted } -Descending |
        Select-Object -First 1
}

function CanRecycle {
    param([string] $Path)
    $full = Get-DeleteTarget -Path $Path
    $null = Get-RecycleBinFolder -Path $full
    $limit = Get-RecycleBinLimit -Path $full
    $size = (Measure-Item -Path $full).bytes
    if ($size -gt $limit) {
        throw "$full holds $(Format-Size $size), more than the Recycle Bin on its drive keeps ($(Format-Size $limit)), so Windows would delete it for good. storage.files.delete deletes it for good, with your yes; or make the Recycle Bin bigger in its Properties."
    }
    return $true
}

# What undo puts back: the item at its path. Its size isn't compared, as a running app may change it.
function RecycledItem {
    param([string] $Path)
    $full = Get-DeleteTarget -Path $Path
    return @{ path = $full; exists = $true }
}

function RecycleItem {
    param([string] $Path)
    $full = Get-DeleteTarget -Path $Path
    $bin = Get-RecycleBinFolder -Path $full
    $measured = Measure-Item -Path $full
    $letters = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789'
    $name = -join (1..6 | ForEach-Object { $letters[(Get-Random -Maximum $letters.Length)] }) + [IO.Path]::GetExtension($full)
    $data = Join-Path $bin ('$R' + $name)
    $index = Join-Path $bin ('$I' + $name)
    if ((Test-Path -LiteralPath $data) -or (Test-Path -LiteralPath $index)) { throw 'That name is taken in the Recycle Bin; run it again.' }

    # A rename on the same drive: instant, and all or nothing (a file a program holds stops it before anything moves).
    Move-Item -LiteralPath $full -Destination $data -ErrorAction Stop
    try {
        Write-RecycleIndex -Index $index -Original $full -Bytes $measured.bytes
    }
    catch {
        Move-Item -LiteralPath $data -Destination $full
        throw
    }
    return @{ path = $full; bytes = $measured.bytes; size = (Format-Size $measured.bytes); files = $measured.files; note = 'In the Recycle Bin: the space is freed once it is emptied (storage.recycle-bin.empty).' }
}

function Get-FullPath {
    param([string] $Path)
    return [IO.Path]::GetFullPath([Environment]::ExpandEnvironmentVariables($Path.Trim().Trim('"'))).TrimEnd('\')
}

function TestRecycled {
    param([string] $Path)
    $full = Get-FullPath -Path $Path
    return (-not (Test-Path -LiteralPath $full)) -and $null -ne (Find-Recycled -Path $full)
}

function RestoreRecycled {
    param([hashtable] $Captured)
    $full = $Captured.path
    $found = Find-Recycled -Path $full
    if (Test-Path -LiteralPath $full) {
        if ($null -eq $found) { return } # it never left (the move failed): nothing to put back
        throw "Something is at $full again, so the recycled item isn't put over it. Move that away, or restore the item from the Recycle Bin by hand (it's listed with its original location)."
    }
    if ($null -eq $found) {
        throw "$full is no longer in the Recycle Bin (it was emptied, or Windows removed it to stay under its size limit), so it can't be put back."
    }
    $parent = Split-Path -Parent $full
    if (-not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
    Move-Item -LiteralPath $found.data -Destination $full -ErrorAction Stop
    Remove-Item -LiteralPath (Join-Path (Split-Path $found.data) ('$I' + (Split-Path $found.data -Leaf).Substring(2))) -Force -ErrorAction SilentlyContinue
}

function CanDelete {
    param([string] $Path)
    $null = Get-DeleteTarget -Path $Path
    return $true
}

function DeleteItem {
    param([string] $Path)
    $full = Get-DeleteTarget -Path $Path
    $before = Measure-Item -Path $full
    # PowerShell 7 removes links inside without following them. Files a program holds stay, and are reported.
    Remove-Item -LiteralPath $full -Recurse -Force -ErrorAction SilentlyContinue
    $left = if (Test-Path -LiteralPath $full) { Measure-Item -Path $full } else { @{ bytes = 0; files = 0 } }
    return @{ path = $full; bytesFreed = $before.bytes - $left.bytes; size = (Format-Size ($before.bytes - $left.bytes)); filesLeft = $left.files }
}

function TestDeleted {
    param([string] $Path)
    $full = Get-FullPath -Path $Path
    if (-not (Test-Path -LiteralPath $full)) { return $true }
    $left = Measure-Item -Path $full
    throw "$($left.files) file(s) in $full are still there, probably held by a running program: close it and run the action again."
}

# ----- apps' caches, from app-caches.json beside this script -----

function Get-AppCacheCatalog {
    $file = Join-Path $PackFolder 'actions\app-caches.json'
    return (Get-Content -LiteralPath $file -Raw | ConvertFrom-Json).caches
}

# The cache's folders that exist, each under the user profile.
function Resolve-AppCache {
    param([string] $App)
    $entry = Get-AppCacheCatalog | Where-Object { $_.id -eq $App }
    if (-not $entry) { throw "Unknown app cache '$App'." }
    $profileDir = $env:USERPROFILE
    $folders = foreach ($pattern in $entry.paths) {
        $text = $pattern.Replace('%LOCALAPPDATA%', $env:LOCALAPPDATA).Replace('%APPDATA%', $env:APPDATA).Replace('%USERPROFILE%', $profileDir)
        if (-not $text.StartsWith($profileDir + '\', 'OrdinalIgnoreCase')) { throw "Refusing '$text': app caches live under the user profile." }
        # * matches one folder name; brackets in names are taken literally.
        Get-Item -Path ($text.Replace('[', '`[').Replace(']', '`]')) -Force -ErrorAction SilentlyContinue | Where-Object { $_.PSIsContainer } | ForEach-Object { $_.FullName }
    }
    return @{ name = $entry.name; processes = @($entry.processes); folders = @($folders) }
}

function AppCacheNotRunning {
    param([string] $App)
    $cache = Resolve-AppCache -App $App
    $running = @($cache.processes | Where-Object { Get-Process -Name $_ -ErrorAction SilentlyContinue })
    if ($running.Count -gt 0) {
        throw "Close $($running -join ', ') first (it may keep running in the background, in the tray or Task Manager): a running app holds its cache."
    }
    return $true
}

function ClearAppCache {
    param([string] $App)
    $cache = Resolve-AppCache -App $App
    $freed = [long]0; $skipped = 0
    $script:ClearCutoffUtc = (Get-Date).ToUniversalTime()
    foreach ($folder in $cache.folders) {
        $cleared = Clear-Folder -Folder $folder
        $freed += $cleared.freed; $skipped += $cleared.skipped
    }
    return @{ app = $App; name = $cache.name; folders = $cache.folders; bytesFreed = $freed; size = (Format-Size $freed); filesInUseSkipped = $skipped }
}

function TestAppCacheCleared {
    param([string] $App)
    return Assert-CacheCleared -Folders (Resolve-AppCache -App $App).folders
}
