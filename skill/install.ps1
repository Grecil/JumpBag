<#
.SYNOPSIS
    Installs JumpBag from this checkout: builds a release, then runs its jumpbag setup.

.DESCRIPTION
    Builds the release for this PC's architecture with build\Publish-Release.ps1 (into artifacts\install), then runs
    "jumpbag setup" from it, which installs it exactly as a downloaded release installs: its own folder under
    %LOCALAPPDATA%\JumpBag\versions, with current pointing to it and on PATH, and the MCP server registered with
    every AI client found here (Claude Code in a terminal or the Claude app's Code tab, the Claude app's chat,
    Cursor, VS Code, Codex), with the skill for Claude Code. The tray icon and the watcher service are off unless
    asked for (-Tray, -Service). Run it again to update: a client still running the old server keeps it until it
    restarts.

    Needs the .NET 10 SDK. Run it from a normal terminal: one inside an app such as Claude's keeps a private copy of
    AppData, so setup stops there.

.PARAMETER Clients
    Register only these: claude-code, claude-desktop, cursor, vscode, codex.

.PARAMETER Tray
    Also start the tray icon, now and at sign-in. Once on, later installs keep it.

.PARAMETER Service
    Also install (or update) the watcher service. Needs an elevated prompt.

.PARAMETER Remove
    Run jumpbag setup --remove instead, with the installed copy (nothing is built). With -Tray or -Service and no
    client named, removes only those.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\skill\install.ps1

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\skill\install.ps1 -Service
#>
param(
    [switch] $Tray,
    [switch] $Service,
    [switch] $Remove,
    [Parameter(ValueFromRemainingArguments = $true)] [string[]] $Clients
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent

# Setup refuses inside a packaged app's terminal; say so before the build, not after it.
$probe = Join-Path $env:LOCALAPPDATA ('jumpbag-install-probe-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $probe | Out-Null
try {
    $private = Get-ChildItem (Join-Path $env:LOCALAPPDATA 'Packages') -Directory -ErrorAction SilentlyContinue |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName ('LocalCache\Local\' + (Split-Path $probe -Leaf))) }
}
finally {
    Remove-Item -LiteralPath $probe -Force
}
if ($private) {
    throw 'This terminal runs inside an app that keeps its own copy of AppData, so the install would be visible only to that app. Run it from a normal terminal (Windows Terminal or PowerShell from the Start menu). Nothing was changed.'
}

$setup = @($Clients | Where-Object { $_ })
if ($Remove) { $setup = @('--remove') + $setup }
if ($Tray) { $setup += '--tray' }
if ($Service) { $setup += '--service' }

$installed = Join-Path $env:LOCALAPPDATA 'JumpBag\current\jumpbag.exe'
if ($Remove -and (Test-Path $installed)) {
    $exe = $installed
}
else {
    $runtime = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'win-arm64' } else { 'win-x64' }
    $out = Join-Path $repo 'artifacts\install'
    & (Join-Path $repo 'build\Publish-Release.ps1') -Runtime $runtime -Out $out -Build
    $exe = Get-ChildItem -LiteralPath $out -Filter jumpbag.exe -Recurse | Select-Object -First 1 -ExpandProperty FullName
}

& $exe setup @setup
exit $LASTEXITCODE
