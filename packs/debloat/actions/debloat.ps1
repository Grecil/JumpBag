# Debloat: remove preinstalled Microsoft Store apps for the current user, reversibly.
#
# Removal is per user only. Windows keeps a provisioned copy of preinstalled apps (for new
# accounts), and undo re-registers that copy from disk, offline. An app with no provisioned copy
# is refused, because it couldn't be put back. The restored copy may be an older version that the
# Microsoft Store then updates.

$script:Store = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications'

function Get-AppPackageName {
    param([string] $App)
    switch ($App) {
        'clipchamp' { return 'Clipchamp.Clipchamp' }
        'news' { return 'Microsoft.BingNews' }
        'weather' { return 'Microsoft.BingWeather' }
        'solitaire' { return 'Microsoft.MicrosoftSolitaireCollection' }
        'get-help' { return 'Microsoft.GetHelp' }
        'tips' { return 'Microsoft.Getstarted' }
        'feedback-hub' { return 'Microsoft.WindowsFeedbackHub' }
        'todo' { return 'Microsoft.Todos' }
        'power-automate' { return 'Microsoft.PowerAutomateDesktop' }
        'microsoft-365-hub' { return 'Microsoft.MicrosoftOfficeHub' }
        'maps' { return 'Microsoft.WindowsMaps' }
        'teams-personal' { return 'MSTeams' }
        'outlook-new' { return 'Microsoft.OutlookForWindows' }
        'xbox-app' { return 'Microsoft.GamingApp' }
        'phone-link' { return 'Microsoft.YourPhone' }
        'people' { return 'Microsoft.People' }
        'skype' { return 'Microsoft.SkypeApp' }
        'mixed-reality-portal' { return 'Microsoft.MixedReality.Portal' }
        '3d-viewer' { return 'Microsoft.Microsoft3DViewer' }
        'dev-home' { return 'Microsoft.Windows.DevHome' }
        'copilot' { return 'Microsoft.Copilot' }
        'family' { return 'MicrosoftCorporationII.MicrosoftFamily' }
        'quick-assist' { return 'MicrosoftCorporationII.QuickAssist' }
        default { throw "Unknown app '$App'." }
    }
}

# The provisioned entry for an app (often a bundle, "..._neutral_~_..."), when its files are on disk.
function Get-ProvisionedEntry {
    param([string] $PackageName)
    $entries = @(Get-ChildItem -LiteralPath $script:Store -ErrorAction SilentlyContinue |
        Where-Object { $_.PSChildName -like "$($PackageName)_*" })
    foreach ($entry in $entries) {
        $path = (Get-ItemProperty -LiteralPath $entry.PSPath -Name Path -ErrorAction SilentlyContinue).Path
        # Windows 10 writes %SYSTEMDRIVE%\Program Files\... as plain text here.
        if ($path -and (Test-Path -LiteralPath ([Environment]::ExpandEnvironmentVariables($path)))) { return $entry.PSChildName }
    }
    return $null
}

# A copy of the package still staged on disk (WindowsApps can't be listed, so ask Windows where it is).
function Get-StagedManifest {
    param([string] $PackageName)
    foreach ($package in @(Get-AppxPackage -AllUsers -Name $PackageName)) {
        $manifest = Join-Path -Path $package.InstallLocation -ChildPath 'AppxManifest.xml'
        if (Test-Path -LiteralPath $manifest) { return $manifest }
    }
    return $null
}

function Get-InstalledApp {
    param([string] $PackageName)
    return Get-AppxPackage -Name $PackageName | Select-Object -First 1
}

function CanRemoveApp {
    param([string] $App)
    $name = Get-AppPackageName -App $App
    $package = Get-InstalledApp -PackageName $name
    if ($null -eq $package) { throw "$App ($name) isn't installed for this user." }
    if ($package.NonRemovable -or $package.IsFramework) { throw "$name is a Windows component that can't be removed." }
    if (-not (Get-ProvisionedEntry -PackageName $name)) {
        throw "Windows keeps no copy of $name to restore it from, so it can't be removed with undo. Uninstall it from Settings, Apps, if you're sure."
    }
    return $true
}

function AppState {
    param([string] $App)
    $name = Get-AppPackageName -App $App
    return @{ package = $name; installed = ($null -ne (Get-InstalledApp -PackageName $name)) }
}

function RemoveApp {
    param([string] $App)
    Get-AppxPackage -Name (Get-AppPackageName -App $App) | Remove-AppxPackage
}

function AppIsRemoved {
    param([string] $App)
    return $null -eq (Get-InstalledApp -PackageName (Get-AppPackageName -App $App))
}

function RestoreApp {
    param([hashtable] $Captured)
    if (-not $Captured.installed) { return }
    if ($null -ne (Get-InstalledApp -PackageName $Captured.package)) { return }

    $manifest = Get-StagedManifest -PackageName $Captured.package
    if (-not $manifest) { throw "No copy of $($Captured.package) is left to restore from. Reinstall it from the Microsoft Store." }
    Add-AppxPackage -Register $manifest -DisableDevelopmentMode
}
