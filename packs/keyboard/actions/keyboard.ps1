# Keyboard layouts. Reading and changing the language list goes through the
# engine's Edit-KeyboardLayout, which keeps the order of languages and never removes the last keyboard.

function GetLayouts {
    return @{ languages = @(Edit-KeyboardLayout -Operation List) }
}

# Windows renames some languages when it saves the list: ja-JP becomes ja, and zh-CN becomes zh-Hans-CN.
function Test-SameLanguage {
    param([string] $A, [string] $B)
    $x = $A -split '-'; $y = $B -split '-'
    return $x[0] -eq $y[0] -and (-not ($x | Where-Object { $_ -notin $y }) -or -not ($y | Where-Object { $_ -notin $x }))
}

function Find-Layout {
    param([string] $Language, [string] $Layout)
    foreach ($entry in (GetLayouts).languages) {
        if ($Language -ne '' -and -not (Test-SameLanguage -A $entry.tag -B $Language)) { continue }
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
