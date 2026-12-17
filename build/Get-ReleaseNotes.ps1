<#
.SYNOPSIS
    Writes a version's section of CHANGELOG.md to a file, for its release page. Stops if there is none.
#>
param(
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [string] $Out
)

$ErrorActionPreference = 'Stop'
$changelog = [IO.File]::ReadAllText((Join-Path (Split-Path $PSScriptRoot -Parent) 'CHANGELOG.md')) -replace "`r`n", "`n"
$section = [regex]::Match($changelog, "(?ms)^## $([regex]::Escape($Version))\n(.*?)(?=^## |\z)").Groups[1].Value.Trim()
if (-not $section) { throw "CHANGELOG.md has no '## $Version' section: write one before tagging." }
[IO.File]::WriteAllText($Out, "$section`n", (New-Object Text.UTF8Encoding $false))
