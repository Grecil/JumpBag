# Keyboard layouts. Reading the language list works in ConstrainedLanguage; changing it goes through the
# engine's Edit-KeyboardLayout, which keeps the order of languages and never removes the last keyboard.

function GetLayouts {
    $languages = @()
    # Get-WinUserLanguageList writes the whole list as one object; foreach enumerates it.
    $list = Get-WinUserLanguageList
    foreach ($language in $list) {
        $languages += @{ tag = "$($language.LanguageTag)"; layouts = @($language.InputMethodTips | ForEach-Object { "$_" }) }
    }
    return @{ languages = $languages }
}

function Find-Layout {
    param([string] $Language, [string] $Layout)
    foreach ($entry in (GetLayouts).languages) {
        if ($Language -ne '' -and $entry.tag -ne $Language) { continue }
        if ($Layout -eq '' -or $entry.layouts -contains $Layout) { return $true }
    }
    return $false
}

function CanAdd {
    param([string] $Language, [string] $Layout = '')
    return Edit-KeyboardLayout -Operation Add -Language $Language -Layout $Layout -Check
}

function Add {
    param([string] $Language, [string] $Layout = '')
    return Edit-KeyboardLayout -Operation Add -Language $Language -Layout $Layout
}

function TestAdded {
    param([string] $Language, [string] $Layout = '')
    if (-not (Find-Layout -Language $Language -Layout $Layout.ToUpperInvariant())) { throw "The keyboard isn't in the language list." }
    return $true
}

function CanRemove {
    param([string] $Layout, [string] $Language = '')
    return Edit-KeyboardLayout -Operation Remove -Language $Language -Layout $Layout -Check
}

function Remove {
    param([string] $Layout, [string] $Language = '')
    return Edit-KeyboardLayout -Operation Remove -Language $Language -Layout $Layout
}

function TestRemoved {
    param([string] $Layout, [string] $Language = '')
    if (Find-Layout -Language $Language -Layout $Layout.ToUpperInvariant()) { throw "$Layout is still in the language list." }
    return $true
}

function RestoreLayouts {
    param($Captured)
    Edit-KeyboardLayout -Operation Restore -Saved @($Captured.languages) | Out-Null
}
