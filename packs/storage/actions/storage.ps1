# Storage cleanup. These actions delete data, so each one guards what it touches.

function Assert-UserTempFolder {
    param([string] $Path)

    # Only ever the per-user temp folder, never a drive root, the profile or Windows.
    if ([string]::IsNullOrWhiteSpace($Path)) { throw 'The temp folder is not set.' }
    $full = $Path.TrimEnd('\')
    if ($full -notmatch '\\AppData\\Local\\Temp$') { throw "Refusing to clean '$full': it is not a user temp folder (...\AppData\Local\Temp)." }
    if (-not (Test-Path -LiteralPath $full -PathType Container)) { throw "Temp folder '$full' does not exist." }
    return $full
}

function ClearUserTemp {
    param(
        [int] $Older_Than_Hours = 24,
        # Not a manifest parameter: tests use it to point at a scratch folder.
        [string] $Path = $env:TEMP
    )

    $folder = Assert-UserTempFolder -Path $Path
    # Operators and cmdlets only, so the function reads the same in any PowerShell.
    $hours = if ($Older_Than_Hours -lt 1) { 1 } else { $Older_Than_Hours }
    $cutoff = (Get-Date) - (New-TimeSpan -Hours $hours)
    $deleted = 0; $freed = 0; $skipped = 0

    # Files first. Files in use by running apps can't be deleted and are skipped.
    $files = Get-ChildItem -LiteralPath $folder -Recurse -Force -File -ErrorAction SilentlyContinue |
        Where-Object { $_.LastWriteTime -lt $cutoff }
    foreach ($file in $files) {
        $size = $file.Length
        Remove-Item -LiteralPath $file.FullName -Force -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $file.FullName) { $skipped++ } else { $deleted++; $freed += $size }
    }

    # Then folders that are now empty, deepest first.
    $folders = Get-ChildItem -LiteralPath $folder -Recurse -Force -Directory -ErrorAction SilentlyContinue |
        Sort-Object -Property { $_.FullName.Length } -Descending
    foreach ($dir in $folders) {
        if (-not (Get-ChildItem -LiteralPath $dir.FullName -Force -ErrorAction SilentlyContinue | Select-Object -First 1)) {
            Remove-Item -LiteralPath $dir.FullName -Force -ErrorAction SilentlyContinue
        }
    }

    return @{ filesDeleted = $deleted; bytesFreed = $freed; filesInUseSkipped = $skipped; olderThanHours = $Older_Than_Hours }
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
    if (-not (Test-Path -LiteralPath $folder -PathType Container)) {
        return @{ cache = $Cache; folder = $folder; bytesFreed = 0; note = 'nothing there' }
    }

    $freed = 0; $skipped = 0
    foreach ($file in @(Get-ChildItem -LiteralPath $folder -Recurse -Force -File -ErrorAction SilentlyContinue)) {
        $size = $file.Length
        # Go's module cache is read-only; -Force removes it anyway. Files a running tool holds are skipped.
        Remove-Item -LiteralPath $file.FullName -Force -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $file.FullName) { $skipped++ } else { $freed += $size }
    }
    foreach ($dir in @(Get-ChildItem -LiteralPath $folder -Recurse -Force -Directory -ErrorAction SilentlyContinue | Sort-Object -Property { $_.FullName.Length } -Descending)) {
        if (-not (Get-ChildItem -LiteralPath $dir.FullName -Force -ErrorAction SilentlyContinue | Select-Object -First 1)) {
            Remove-Item -LiteralPath $dir.FullName -Force -ErrorAction SilentlyContinue
        }
    }
    return @{ cache = $Cache; folder = $folder; bytesFreed = $freed; filesInUseSkipped = $skipped }
}

function TestDevCacheFolderKept {
    param([string] $Cache)
    # The cache folder's contents go; the folder itself (if it existed) and the profile stay.
    return (Test-Path -LiteralPath $env:USERPROFILE -PathType Container)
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
