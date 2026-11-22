<#
.SYNOPSIS
    Installs the agent tools for Claude Code.

.DESCRIPTION
    1. Publishes the read-only MCP server (agent-mcp.exe) to its own versioned folder,
       <InstallDir>\mcp\<date-time>, and registers it with Claude Code as the user-scoped MCP
       server "agent". A server that is already running keeps working from its old folder until
       its session ends, so installing never needs to stop it. Old folders no server runs from
       are removed.
    2. Publishes the CLI (agent.exe) to <InstallDir>\cli and copies the packs to <InstallDir>\packs.
    3. Copies every skill folder to ~/.claude/skills.

    Needs the .NET 10 SDK and Claude Code. Uses "claude" from PATH, or the copy bundled with the
    Claude desktop app. Run it again to update; it only ever replaces its own earlier install.
    -SkipMcp leaves the MCP server alone.
#>
param(
    [string] $InstallDir = (Join-Path $env:LOCALAPPDATA 'Agent'),
    [string] $Claude,
    [switch] $SkipMcp
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$mcpRoot = Join-Path $InstallDir 'mcp'
$bin = Join-Path $mcpRoot (Get-Date -Format 'yyyyMMdd-HHmmss')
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

    # Refuse to replace an unrelated server that happens to be called "agent"; ours lives under $InstallDir.
    $existing = Invoke-Native { & $Claude mcp get agent } | Out-String
    $alreadyInstalled = $LASTEXITCODE -eq 0
    if ($alreadyInstalled -and $existing -notlike "*$InstallDir\*agent-mcp.exe*") {
        throw "A different MCP server named 'agent' is already registered. Remove or rename it first:`n$existing"
    }

    Write-Host "Publishing the MCP server to $bin"
    Invoke-Native { dotnet publish (Join-Path $repo 'src\Agent.Mcp') --configuration Release --output $bin --nologo } | Write-Host
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish of the MCP server failed.' }

    Write-Host 'Registering the MCP server with Claude Code'
    if ($alreadyInstalled) {
        Invoke-Native { & $Claude mcp remove agent --scope user } | Out-Null
    }
    Invoke-Native { & $Claude mcp add --scope user agent -- $exe } | Write-Host
    if ($LASTEXITCODE -ne 0) { throw 'claude mcp add failed.' }

    # Remove earlier server folders, except ones a running session still uses (removed on a later install).
    $running = @(Get-Process agent-mcp -ErrorAction SilentlyContinue | ForEach-Object { $_.Path } | Where-Object { $_ })
    $old = @(Get-ChildItem -Path $mcpRoot -Directory -ErrorAction SilentlyContinue | Where-Object { $_.FullName -ne $bin }) +
        @(Get-Item -Path (Join-Path $InstallDir 'bin') -ErrorAction SilentlyContinue)
    foreach ($folder in $old) {
        $inUse = $running | Where-Object { $_.StartsWith($folder.FullName + '\', [StringComparison]::OrdinalIgnoreCase) }
        if ($inUse) {
            Write-Host "Keeping $($folder.FullName): a running session still uses it."
        }
        else {
            Remove-Item -LiteralPath $folder.FullName -Recurse -Force
            Write-Host "Removed old server folder $($folder.FullName)"
        }
    }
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
