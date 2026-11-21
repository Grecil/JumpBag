<#
.SYNOPSIS
    Installs the agent tools for Claude Code.

.DESCRIPTION
    1. Publishes the read-only MCP server (agent-mcp.exe) to <InstallDir>\bin and registers it
       with Claude Code as the user-scoped MCP server "agent".
    2. Publishes the CLI (agent.exe) to <InstallDir>\cli and copies the packs to <InstallDir>\packs.
    3. Copies the skills (windows-insight, windows-registry) to ~/.claude/skills.

    Needs the .NET 10 SDK and Claude Code. Uses "claude" from PATH, or the copy bundled with the
    Claude desktop app. Run it again to update; it only ever replaces its own earlier install.
    -SkipMcp leaves the MCP server alone (for example while a Claude Code session is using it).
#>
param(
    [string] $InstallDir = (Join-Path $env:LOCALAPPDATA 'Agent'),
    [string] $Claude,
    [switch] $SkipMcp
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$bin = Join-Path $InstallDir 'bin'
$cli = Join-Path $InstallDir 'cli'
$packs = Join-Path $InstallDir 'packs'
$exe = Join-Path $bin 'agent-mcp.exe'

# Windows PowerShell 5.1 turns a native program's stderr into a fatal error under 'Stop',
# so native commands run with 'Continue' and are judged by their exit code alone.
function Invoke-Native([scriptblock] $Command) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $Command 2>&1 | ForEach-Object { "$_" }
    }
    finally {
        $ErrorActionPreference = $previous
    }
}

function Find-Claude {
    $onPath = Get-Command claude -ErrorAction SilentlyContinue
    if ($onPath) { return $onPath.Source }

    # The Claude desktop app bundles the CLI under %LOCALAPPDATA%\Claude-Data\<account>\claude-code\<version>\.
    Get-ChildItem (Join-Path $env:LOCALAPPDATA 'Claude-Data') -Directory -ErrorAction SilentlyContinue |
        ForEach-Object { Get-ChildItem (Join-Path $_.FullName 'claude-code') -Directory -ErrorAction SilentlyContinue } |
        Sort-Object { try { [version]$_.Name } catch { [version]'0.0' } } -Descending |
        ForEach-Object { Get-ChildItem $_.FullName -Recurse -Filter claude.exe -ErrorAction SilentlyContinue } |
        Select-Object -First 1 -ExpandProperty FullName
}

if (-not $SkipMcp) {
    if (-not $Claude) { $Claude = Find-Claude }
    if (-not $Claude -or -not (Test-Path $Claude)) {
        throw 'Claude Code was not found. Install it, or pass its path with -Claude.'
    }
    Write-Host "Using Claude Code at $Claude"

    # Refuse to replace an unrelated server that happens to be called "agent".
    $existing = Invoke-Native { & $Claude mcp get agent } | Out-String
    $alreadyInstalled = $LASTEXITCODE -eq 0
    if ($alreadyInstalled -and $existing -notlike "*$exe*") {
        throw "A different MCP server named 'agent' is already registered. Remove or rename it first:`n$existing"
    }

    Write-Host "Publishing the MCP server to $bin"
    Invoke-Native { dotnet publish (Join-Path $repo 'src\Agent.Mcp') --configuration Release --output $bin --nologo } | Write-Host
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed. If a Claude Code session is using the server, close it or use -SkipMcp.' }

    Write-Host 'Registering the MCP server with Claude Code'
    if ($alreadyInstalled) {
        Invoke-Native { & $Claude mcp remove agent --scope user } | Out-Null
    }
    Invoke-Native { & $Claude mcp add --scope user agent -- $exe } | Write-Host
    if ($LASTEXITCODE -ne 0) { throw 'claude mcp add failed.' }
}

Write-Host "Publishing the CLI to $cli"
Invoke-Native { dotnet publish (Join-Path $repo 'src\Agent.Cli') --configuration Release --output $cli --nologo } | Write-Host
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish of the CLI failed.' }

Write-Host "Copying packs to $packs"
if (Test-Path $packs) { Remove-Item -LiteralPath $packs -Recurse -Force }
Copy-Item -Path (Join-Path $repo 'packs') -Destination $packs -Recurse

$skills = Join-Path $env:USERPROFILE '.claude\skills'
Write-Host "Copying skills to $skills"
New-Item -ItemType Directory -Force -Path $skills | Out-Null
foreach ($skill in Get-ChildItem -Path $PSScriptRoot -Directory | Where-Object { Test-Path (Join-Path $_.FullName 'SKILL.md') }) {
    $target = Join-Path $skills $skill.Name
    if (Test-Path $target) { Remove-Item -LiteralPath $target -Recurse -Force }
    Copy-Item -Path $skill.FullName -Destination $skills -Recurse
}

Write-Host "Done. The CLI is $cli\agent.exe. Start a new Claude Code session to pick up the changes."
