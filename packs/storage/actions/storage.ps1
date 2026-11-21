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
    # ConstrainedLanguage allows operators and cmdlets here, not .NET method calls.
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
