# Themes. The engine's Set-DesktopTheme reads and checks the theme file (yours in
# %LOCALAPPDATA%\Agent\themes first, then this pack's themes folder) and writes it;
# Get-DesktopTheme saves every value a theme can change, and Restore-DesktopTheme puts them back.

function Get-BuiltInThemes { return Join-Path $PackFolder 'themes' }

function CanApply {
    param([string] $Theme)
    return Set-DesktopTheme -Theme $Theme -BuiltIn (Get-BuiltInThemes) -Operation Check
}

function GetLook { return Get-DesktopTheme }

function ApplyTheme {
    param([string] $Theme)
    return Set-DesktopTheme -Theme $Theme -BuiltIn (Get-BuiltInThemes) -Operation Apply
}

function TestTheme {
    param([string] $Theme)
    return Set-DesktopTheme -Theme $Theme -BuiltIn (Get-BuiltInThemes) -Operation Verify
}

function RestoreLook {
    param($Captured)
    Restore-DesktopTheme -Saved $Captured
}
