# Windows File Recovery (winfr), Microsoft's command-line tool from the Microsoft Store
# (product 9N26S50LN705). winfr reads the source drive directly and writes recovered copies
# into a "Recovery_<date and time>" folder inside the destination. It needs administrator rights.

function Get-WinfrPath { return "$env:LOCALAPPDATA\Microsoft\WindowsApps\winfr.exe" }

function WinfrInstalled {
    if (Test-Path -LiteralPath (Get-WinfrPath)) { return $true }
    throw 'Windows File Recovery (winfr) is not installed. Install it first with recovery.winfr.install, or from the Microsoft Store.'
}

function WinfrState { return @{ installed = (Test-Path -LiteralPath (Get-WinfrPath)) } }

function WingetAvailable {
    # winget comes with the App Installer from the Store; some editions and fresh images don't have it.
    if (Test-Path -LiteralPath "$env:LOCALAPPDATA\Microsoft\WindowsApps\winget.exe") { return $true }
    throw 'winget (App Installer) is not available, so Windows File Recovery can''t be installed this way. Install it from the Microsoft Store instead.'
}

function InstallWinfr {
    if (Test-Path -LiteralPath (Get-WinfrPath)) { return @{ alreadyInstalled = $true } }
    winget install --id 9N26S50LN705 --source msstore --accept-package-agreements --accept-source-agreements --disable-interactivity
    if ($LASTEXITCODE -ne 0) { throw "winget could not install Windows File Recovery (exit code $LASTEXITCODE)." }
    return @{ installed = $true }
}

function UninstallWinfr {
    param([hashtable] $Captured)

    # Only remove it if this action installed it: it was missing before, and it's there now. When the
    # install itself failed there is nothing to undo, and winget may not even be present.
    if ($Captured.installed) { return }
    if (-not (Test-Path -LiteralPath (Get-WinfrPath))) { return }
    winget uninstall --id 9N26S50LN705 --source msstore --disable-interactivity
    if ($LASTEXITCODE -ne 0) { throw "winget could not uninstall Windows File Recovery (exit code $LASTEXITCODE)." }
}

function Get-WinfrArguments {
    param([string] $Source, [string] $Destination, [string] $Mode = 'regular', [string] $Filter = '')

    if ($Source -notmatch '^[A-Za-z]:?\\?$') { throw "Source must be a drive letter such as C: (got '$Source')." }
    $sourceDrive = $Source.Substring(0, 1).ToUpperInvariant() + ':'

    if ($Destination -notmatch '^[A-Za-z]:\\') { throw "Destination must be a full folder path on another drive, such as E:\Recovered (got '$Destination')." }
    $destinationDrive = $Destination.Substring(0, 1).ToUpperInvariant() + ':'
    if ($destinationDrive -eq $sourceDrive) {
        throw "The destination must be on a different drive than $($sourceDrive): writing to the same drive can overwrite the very files being recovered."
    }

    if ($Mode -notin @('regular', 'extensive')) { throw "Mode must be regular or extensive (got '$Mode')." }

    # /a accepts winfr's prompts so it can run unattended; the user approved the run itself.
    $arguments = @($sourceDrive, $Destination, "/$Mode", '/a')
    foreach ($part in ($Filter -split ';')) {
        $item = $part.Trim()
        if ($item) { $arguments += '/n'; $arguments += $item }
    }
    return $arguments
}

function ValidateRun {
    param([string] $Source, [string] $Destination, [string] $Mode = 'regular', [string] $Filter = '')
    Get-WinfrArguments -Source $Source -Destination $Destination -Mode $Mode -Filter $Filter | Out-Null
    return $true
}

function RunWinfr {
    param([string] $Source, [string] $Destination, [string] $Mode = 'regular', [string] $Filter = '')

    $arguments = Get-WinfrArguments -Source $Source -Destination $Destination -Mode $Mode -Filter $Filter
    if (-not (Test-Path -LiteralPath $Destination)) { New-Item -ItemType Directory -Path $Destination -Force | Out-Null }

    $output = winfr @arguments 2>&1
    $exit = $LASTEXITCODE
    $tail = @($output | Select-Object -Last 15 | ForEach-Object { "$_" })
    if ($exit -ne 0) { throw "winfr exited with code $exit. Last output: $($tail -join ' | ')" }

    return @{ exitCode = $exit; destination = $Destination; command = "winfr $($arguments -join ' ')"; lastOutput = $tail }
}
