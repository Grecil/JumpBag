<#
.SYNOPSIS
    Installs JumpBag for Claude Code.

.DESCRIPTION
    1. Publishes the read-only MCP server (jumpbag-mcp.exe) to its own versioned folder,
       <InstallDir>\mcp\<date-time>, and registers it with Claude Code as the user-scoped MCP
       server "jumpbag". A server that is already running keeps working from its old folder until
       its session ends, so installing never needs to stop it. Old folders no server runs from
       are removed.
    2. Publishes the CLI (jumpbag.exe) to <InstallDir>\cli and copies the packs to <InstallDir>\packs.
    3. Copies every skill folder to ~/.claude/skills.

    Needs the .NET 10 SDK and Claude Code. Uses "claude" from PATH, or the copy bundled with the
    Claude desktop app. Run it again to update; it only ever replaces its own earlier install.
    -SkipMcp leaves the MCP server alone.

    -Service also installs (or updates) the JumpBag service. Its watcher turns event log events into explained
    findings; its action server makes changes that need administrator rights once a person approves each in a
    dialog at the desktop, so Claude Code needn't run elevated. It runs as LocalSystem, so it and the packs it reads go to Program Files, which
    only administrators can change. Needs an elevated prompt. -RemoveService stops and removes it,
    with its program folder and findings.

    -Machine (elevated) also publishes the CLI and packs to %ProgramFiles%\JumpBag, for changes that need
    administrator rights: an elevated jumpbag.exe refuses to run from, or load packs or a journal from,
    folders a normal account can change. -Service includes it, and an elevated install keeps an
    existing machine install current. -RemoveMachine removes it (the journal is kept for undo).

    Run from a packaged app's terminal (the Claude desktop app's), whose writes to new AppData folders and
    to HKCU Run stay private to that app, it creates the install folder and sets the Run value from a
    process started outside the app, and moves anything an earlier install left in the private copy.

    Installs from before the rename to JumpBag (the "Agent" folders, the AgentWatcher service and the MCP
    server "agent") are moved over: the journal, driver backups and findings keep working for undo, and
    the old program folders, service, tray start and MCP registration are removed.

    -Tray also installs the watcher's tray icon for the current user (<InstallDir>\tray) and starts it
    at sign-in (HKCU Run). It only reads the service's findings. -RemoveTray removes both.
#>
param(
    [string] $InstallDir = (Join-Path $env:LOCALAPPDATA 'JumpBag'),
    [string] $Claude,
    [switch] $SkipMcp,
    [switch] $Service,
    [switch] $RemoveService,
    [switch] $Tray,
    [switch] $RemoveTray,
    [switch] $Machine,
    [switch] $RemoveMachine
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$mcpRoot = Join-Path $InstallDir 'mcp'
$bin = Join-Path $mcpRoot (Get-Date -Format 'yyyyMMdd-HHmmss')
$cli = Join-Path $InstallDir 'cli'
$packs = Join-Path $InstallDir 'packs'
$exe = Join-Path $bin 'jumpbag-mcp.exe'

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

# ----- Before anything else: changes from an earlier install still waiting to be settled -----
# A dead-man's switch task settles its change with the program that made it. Moving that install away first
# would leave the change unsettled for good, so the installer stops here and changes nothing.
$pendingOld = @(Get-ScheduledTask -TaskPath '\Agent\' -ErrorAction SilentlyContinue)
if ($pendingOld.Count -gt 0) {
    throw ("$($pendingOld.Count) change(s) made by the earlier install are still waiting for their dead-man's switch " +
        "(Task Scheduler, folder \Agent\). Nothing was changed. Let them settle first: each finishes on its own a minute " +
        "after its window, or run the earlier CLI's journal from an elevated prompt (`"$env:ProgramFiles\Agent\cli\agent.exe`" journal). " +
        'Then run this installer again.')
}

# ----- Running inside a packaged app (the Claude desktop app) -----
# Programs a packaged app starts see a private copy of AppData: a folder they create there, and the HKCU
# Run value, exist only for that app. Installed from Claude Code's terminal, the CLI, the journal and the
# tray's start at sign-in would be invisible to a normal terminal and to Windows. Writes into a folder
# that already exists outside go to the real one, so the install folder is created (and anything already
# in the private copy moved there) by a process started outside the app: Win32_Process.Create via WMI.

function Get-PrivateAppData {
    # The private copy of %LOCALAPPDATA% this process writes to, or $null when writes are real.
    $probe = 'jumpbag-install-probe-' + [guid]::NewGuid().ToString('N').Substring(0, 8)
    $path = Join-Path $env:LOCALAPPDATA $probe
    New-Item -ItemType Directory -Path $path | Out-Null
    try {
        $found = Get-ChildItem (Join-Path $env:LOCALAPPDATA 'Packages') -Directory -ErrorAction SilentlyContinue |
            Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName "LocalCache\Local\$probe") } | Select-Object -First 1
        if ($found) { return Join-Path $found.FullName 'LocalCache\Local' }
        return $null
    }
    finally {
        Remove-Item -LiteralPath $path -Force
    }
}

function Invoke-Outside([string] $CommandLine, [switch] $NoWait) {
    # Starts a process outside the packaged app, as this user, and waits for it unless -NoWait.
    $result = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = $CommandLine }
    if ($result.ReturnValue -ne 0) { throw "Couldn't start '$CommandLine' outside the app (WMI returned $($result.ReturnValue))." }
    if ($NoWait) { return }
    while (Get-Process -Id $result.ProcessId -ErrorAction SilentlyContinue) { Start-Sleep -Milliseconds 200 }
}

function New-RealFolder([string] $Path) {
    # A folder this process creates while a private copy of its parent exists (a file in use kept it)
    # would be private too, so folders the install writes into are created from outside first.
    if ($privateAppData -and $Path.StartsWith($env:LOCALAPPDATA + '\', 'OrdinalIgnoreCase')) {
        # Not skipped when the folder seems to exist: this process may be seeing only the private copy.
        Invoke-Outside "cmd.exe /d /c if not exist `"$Path\`" mkdir `"$Path`""
    }
    else {
        New-Item -ItemType Directory -Force -Path $Path | Out-Null
    }
}

$privateAppData = Get-PrivateAppData
if ($privateAppData -and $InstallDir.StartsWith($env:LOCALAPPDATA + '\', 'OrdinalIgnoreCase')) {
    Write-Host 'Running inside an app that keeps its own copy of AppData; installing to the real folder instead.'
    New-RealFolder $InstallDir
    $privateCopy = Join-Path $privateAppData $InstallDir.Substring($env:LOCALAPPDATA.Length + 1)
    if (Test-Path -LiteralPath $privateCopy) {
        # Earlier installs (and the journal, which undo needs) move to the real folder. A file in use,
        # such as a running MCP server, stays behind until the next install.
        Write-Host "Moving the earlier install from $privateCopy"
        Get-Process -Name 'jumpbag-tray' -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$InstallDir\*" } | Stop-Process -Force
        Invoke-Outside "robocopy.exe `"$privateCopy`" `"$InstallDir`" /E /MOVE /R:1 /W:1 /NP /NFL /NDL /NJH /NJS"
        if (Test-Path -LiteralPath $privateCopy) {
            Write-Host "Some files were in use and stay in $privateCopy until the next install."
        }
    }
}

# ----- Installs from before the rename to JumpBag -----
# The journal is what undo needs, so it moves to the new folder; the old CLI, packs and tray go. Server
# folders a running session still uses stay until a later install.
$oldUserDir = Join-Path $env:LOCALAPPDATA 'Agent'
function Move-Folder([string] $From, [string] $To) {
    $command = "robocopy.exe `"$From`" `"$To`" /E /MOVE /R:1 /W:1 /NP /NFL /NDL /NJH /NJS"
    if ($privateAppData) { Invoke-Outside $command } else { Invoke-Native { cmd.exe /d /c $command } | Out-Null }
}
if ($InstallDir -eq (Join-Path $env:LOCALAPPDATA 'JumpBag')) {
    $oldCopies = @($oldUserDir)
    if ($privateAppData) { $oldCopies += Join-Path $privateAppData 'Agent' }
    foreach ($old in $oldCopies | Where-Object { Test-Path -LiteralPath $_ }) {
        Write-Host "Moving the journal and saved data from the earlier install in $old"
        Get-Process -Name 'agent-tray' -ErrorAction SilentlyContinue | Stop-Process -Force
        New-RealFolder $InstallDir
        # Data (the journal, saved benchmarks, kernel memory samples) moves; the program folders go.
        $programFolders = 'cli', 'packs', 'tray', 'bin', 'mcp'
        foreach ($item in Get-ChildItem -LiteralPath $old -Force | Where-Object { $programFolders -notcontains $_.Name }) {
            if ($item.PSIsContainer) { Move-Folder $item.FullName (Join-Path $InstallDir $item.Name) }
            elseif ($privateAppData) { Invoke-Outside "cmd.exe /d /c move /y `"$($item.FullName)`" `"$InstallDir\`"" }
            else { Move-Item -LiteralPath $item.FullName -Destination $InstallDir -Force }
        }
        foreach ($name in 'cli', 'packs', 'tray', 'bin') {
            $folder = Join-Path $old $name
            if (Test-Path -LiteralPath $folder) { Remove-Item -LiteralPath $folder -Recurse -Force -ErrorAction SilentlyContinue }
        }
        $running = @(Get-Process agent-mcp -ErrorAction SilentlyContinue | ForEach-Object { $_.Path } | Where-Object { $_ })
        foreach ($folder in Get-ChildItem -LiteralPath (Join-Path $old 'mcp') -Directory -ErrorAction SilentlyContinue) {
            if (-not ($running | Where-Object { $_.StartsWith($folder.FullName + '\', [StringComparison]::OrdinalIgnoreCase) })) {
                Remove-Item -LiteralPath $folder.FullName -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
        # Only empty folders go here; without -Recurse a non-empty one would prompt.
        foreach ($folder in (Join-Path $old 'mcp'), $old) {
            if ((Test-Path -LiteralPath $folder) -and -not (Get-ChildItem -LiteralPath $folder -Force)) { Remove-Item -LiteralPath $folder -Force }
        }
        if (Test-Path -LiteralPath $old) { Write-Host "Some files in $old are in use (a running session's MCP server); the next install removes them." }
    }
    if ((Get-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'AgentWatcherTray' -ErrorAction SilentlyContinue) -or $privateAppData) {
        if ($privateAppData) {
            Invoke-Outside 'reg.exe delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v AgentWatcherTray /f'
        }
        Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'AgentWatcherTray' -ErrorAction SilentlyContinue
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

    # The server was called "agent" before the rename; that registration goes if it's ours.
    $before = Invoke-Native { & $Claude mcp get agent } | Out-String
    if ($LASTEXITCODE -eq 0 -and $before -like "*$oldUserDir\*agent-mcp.exe*") {
        Write-Host "Removing the earlier MCP server registration 'agent'"
        Invoke-Native { & $Claude mcp remove agent --scope user } | Out-Null
    }

    # Refuse to replace an unrelated server that happens to be called "jumpbag"; ours lives under $InstallDir.
    $existing = Invoke-Native { & $Claude mcp get jumpbag } | Out-String
    $alreadyInstalled = $LASTEXITCODE -eq 0
    if ($alreadyInstalled -and $existing -notlike "*$InstallDir\*jumpbag-mcp.exe*") {
        throw "A different MCP server named 'jumpbag' is already registered. Remove or rename it first:`n$existing"
    }

    Write-Host "Publishing the MCP server to $bin"
    New-RealFolder $mcpRoot
    New-RealFolder $bin
    Invoke-Native { dotnet publish (Join-Path $repo 'src\JumpBag.Mcp') --configuration Release --output $bin --nologo } | Write-Host
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish of the MCP server failed.' }

    Write-Host 'Registering the MCP server with Claude Code'
    if ($alreadyInstalled) {
        Invoke-Native { & $Claude mcp remove jumpbag --scope user } | Out-Null
    }
    Invoke-Native { & $Claude mcp add --scope user jumpbag -- $exe } | Write-Host
    if ($LASTEXITCODE -ne 0) { throw 'claude mcp add failed.' }

    # Remove earlier server folders, except ones a running session still uses (removed on a later install).
    $running = @(Get-Process jumpbag-mcp -ErrorAction SilentlyContinue | ForEach-Object { $_.Path } | Where-Object { $_ })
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
New-RealFolder $cli
Invoke-Native { dotnet publish (Join-Path $repo 'src\JumpBag.Cli') --configuration Release --output $cli --nologo } | Write-Host
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish of the CLI failed.' }

# The folder is emptied rather than replaced, so it stays the real one (see New-RealFolder).
Write-Host "Copying packs to $packs"
if (Test-Path $packs) { Get-ChildItem -LiteralPath $packs -Force | Remove-Item -Recurse -Force }
New-RealFolder $packs
Copy-Item -Path (Join-Path $repo 'packs\*') -Destination $packs -Recurse

$skills = Join-Path $env:USERPROFILE '.claude\skills'
Write-Host "Copying skills to $skills"
New-Item -ItemType Directory -Force -Path $skills | Out-Null
foreach ($skill in Get-ChildItem -Path $PSScriptRoot -Directory | Where-Object { Test-Path (Join-Path $_.FullName 'SKILL.md') }) {
    $target = Join-Path $skills $skill.Name
    if (Test-Path $target) { Remove-Item -LiteralPath $target -Recurse -Force }
    Copy-Item -Path $skill.FullName -Destination $skills -Recurse
}

# Before the single "windows" skill, each area was its own skill. Installing removes those, so they
# don't keep loading beside it.
$retired = 'windows-accounts', 'windows-apps', 'windows-bitlocker', 'windows-bsod', 'windows-dev', 'windows-disks', 'windows-drivers',
    'windows-event-logs', 'windows-file-recovery', 'windows-group-policy', 'windows-insight', 'windows-network', 'windows-peripherals',
    'windows-power', 'windows-registry', 'windows-repair', 'windows-ricing', 'windows-robocopy', 'windows-sandbox', 'windows-settings',
    'windows-sharing', 'windows-sysinternals', 'windows-wsl'
foreach ($name in $retired) {
    $old = Join-Path $skills $name
    if (Test-Path $old) { Remove-Item -LiteralPath $old -Recurse -Force }
}

$serviceName = 'JumpBag'
$serviceRoot = Join-Path $env:ProgramFiles 'JumpBag'
$serviceFindings = Join-Path $env:ProgramData 'JumpBag\watcher'

function Test-Elevated {
    $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Assert-Elevated {
    if (-not (Test-Elevated)) {
        throw 'The machine install (CLI, packs and watcher service in Program Files) needs an elevated (administrator) prompt.'
    }
}

# The machine install: the CLI and packs where only administrators can change them. Elevated runs
# refuse anything else, because a normal account's programs could swap files in its own folders.
function Install-MachineFiles {
    $machineCli = Join-Path $serviceRoot 'cli'
    Write-Host "Publishing the CLI for elevated use to $machineCli"
    Invoke-Native { dotnet publish (Join-Path $repo 'src\JumpBag.Cli') --configuration Release --output $machineCli --nologo --disable-build-servers } | Write-Host
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish of the machine CLI failed.' }

    $machinePacks = Join-Path $serviceRoot 'packs'
    Write-Host "Copying packs to $machinePacks"
    if (Test-Path $machinePacks) { Remove-Item -LiteralPath $machinePacks -Recurse -Force }
    Copy-Item -Path (Join-Path $repo 'packs') -Destination $machinePacks -Recurse
    Protect-MachineFolder
}

# Files keep the owner of whatever process wrote them (a reused build server can run without admin
# rights), and an owner can change a file's permissions. So the whole machine folder is given to
# Administrators and reset to inherit Program Files' permissions, which only administrators can change.
function Protect-MachineFolder {
    Invoke-Native { icacls.exe $serviceRoot /setowner '*S-1-5-32-544' /T /C /Q } | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Couldn't give $serviceRoot to Administrators." }
    Invoke-Native { icacls.exe $serviceRoot /reset /T /C /Q } | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Couldn't reset the permissions of $serviceRoot." }
}

function Stop-Watcher {
    $existing = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
    if ($existing -and $existing.Status -ne 'Stopped') {
        Stop-Service -Name $serviceName -Force
        $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
    return $existing
}

# Before the rename the service was AgentWatcher, in %ProgramFiles%\Agent, with its journal, driver backups
# and findings in %ProgramData%\Agent. The service and program folder go; the data moves, so undo keeps
# working. Runs on every elevated install.
function Move-OldMachineInstall {
    $old = Get-Service -Name 'AgentWatcher' -ErrorAction SilentlyContinue
    if ($old) {
        Write-Host 'Removing the earlier AgentWatcher service'
        if ($old.Status -ne 'Stopped') { Stop-Service -Name 'AgentWatcher' -Force; $old.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30)) }
        Invoke-Native { sc.exe delete AgentWatcher } | Out-Null
    }
    $oldData = Join-Path $env:ProgramData 'Agent'
    if (Test-Path -LiteralPath $oldData) {
        Write-Host "Moving $oldData (journal, driver backups, findings) to $(Join-Path $env:ProgramData 'JumpBag')"
        # /COPYALL keeps each folder's permissions: the journal is admin-only, and the elevated CLI refuses it otherwise.
        Invoke-Native { robocopy.exe $oldData (Join-Path $env:ProgramData 'JumpBag') /E /MOVE /COPYALL /DCOPY:DAT /R:1 /W:1 /NP /NFL /NDL /NJH /NJS } | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "Moving $oldData failed (robocopy exit code $LASTEXITCODE); nothing was removed from it." }
    }
    $oldProgram = Join-Path $env:ProgramFiles 'Agent'
    if (Test-Path -LiteralPath $oldProgram) {
        Write-Host "Removing $oldProgram"
        Remove-Item -LiteralPath $oldProgram -Recurse -Force
    }
}

if (Test-Elevated) { Move-OldMachineInstall }

if ($RemoveService -or $RemoveMachine) {
    Assert-Elevated
    if (Stop-Watcher) {
        Invoke-Native { sc.exe delete $serviceName } | Write-Host
    }
    $remove = if ($RemoveMachine) { @($serviceRoot, $serviceFindings) } else { @((Join-Path $serviceRoot 'service'), $serviceFindings) }
    foreach ($folder in $remove) {
        if (Test-Path $folder) { Remove-Item -LiteralPath $folder -Recurse -Force }
    }
    Write-Host ($(if ($RemoveMachine) { 'Removed the machine install (CLI, packs, watcher service and its findings). The journal in ProgramData\JumpBag\journal is kept for undo.' } else { 'Removed the watcher service and its findings.' }))
}
elseif ($Service) {
    Assert-Elevated
    $existing = Stop-Watcher
    Install-MachineFiles
    $serviceBin = Join-Path $serviceRoot 'service'
    Write-Host "Publishing the watcher service to $serviceBin"
    Invoke-Native { dotnet publish (Join-Path $repo 'src\JumpBag.Service') --configuration Release --output $serviceBin --nologo --disable-build-servers } | Write-Host
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish of the service failed.' }

    if (-not $existing) {
        $binPath = '"' + (Join-Path $serviceBin 'jumpbag-service.exe') + '"'
        Invoke-Native { sc.exe create $serviceName binPath= $binPath start= delayed-auto DisplayName= 'JumpBag' } | Write-Host
        if ($LASTEXITCODE -ne 0) { throw 'Creating the watcher service failed.' }
        Invoke-Native { sc.exe failure $serviceName reset= 86400 actions= restart/60000/restart/60000// } | Out-Null
    }
    Invoke-Native { sc.exe description $serviceName 'JumpBag: turns event log events into explained findings, and makes changes that need administrator rights once you approve each in a dialog at the desktop.' } | Out-Null

    Protect-MachineFolder
    Start-Service -Name $serviceName
    Write-Host "The JumpBag service is running. Findings: $serviceFindings (jumpbag findings shows them). Changes that need administrator rights are approved in a dialog at the desktop."
}
elseif ($Machine -or ((Test-Elevated) -and (Test-Path (Join-Path $serviceRoot 'cli')))) {
    # -Machine, or an elevated run with a machine install already there: keep it current.
    Assert-Elevated
    $running = Get-Service -Name $serviceName -ErrorAction SilentlyContinue | Where-Object Status -eq 'Running'
    if ($running) { Stop-Watcher | Out-Null }
    Install-MachineFiles
    if ($running) { Start-Service -Name $serviceName }
    Write-Host "Elevated changes run with $(Join-Path $serviceRoot 'cli\jumpbag.exe')."
}

$trayDir = Join-Path $InstallDir 'tray'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$trayValue = 'JumpBagTray'

function Stop-Tray {
    Get-Process -Name 'jumpbag-tray' -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$trayDir*" } | Stop-Process -Force
}

# Inside a packaged app the Run value would be the app's private copy, so reg.exe sets it from outside.
function Set-TrayAutostart([string] $TrayExe) {
    Remove-ItemProperty -Path $runKey -Name $trayValue -ErrorAction SilentlyContinue
    if ($privateAppData) {
        if ($TrayExe) {
            Invoke-Outside "reg.exe add `"HKCU\Software\Microsoft\Windows\CurrentVersion\Run`" /v $trayValue /t REG_SZ /d `"\`"$TrayExe\`"`" /f"
        }
        else {
            Invoke-Outside "reg.exe delete `"HKCU\Software\Microsoft\Windows\CurrentVersion\Run`" /v $trayValue /f"
        }
    }
    elseif ($TrayExe) {
        Set-ItemProperty -Path $runKey -Name $trayValue -Value ('"' + $TrayExe + '"')
    }
}

if ($RemoveTray) {
    Stop-Tray
    Set-TrayAutostart $null
    if (Test-Path $trayDir) { Remove-Item -LiteralPath $trayDir -Recurse -Force }
    Write-Host 'Removed the tray icon and its start at sign-in.'
}
elseif ($Tray) {
    Stop-Tray
    Write-Host "Publishing the tray icon to $trayDir"
    New-RealFolder $trayDir
    Invoke-Native { dotnet publish (Join-Path $repo 'src\JumpBag.Tray') --configuration Release --output $trayDir --nologo } | Write-Host
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish of the tray app failed.' }
    $trayExe = Join-Path $trayDir 'jumpbag-tray.exe'
    Set-TrayAutostart $trayExe
    if ($privateAppData) { Invoke-Outside "`"$trayExe`"" -NoWait } else { Start-Process -FilePath $trayExe }
    Write-Host 'The tray icon is running and starts at sign-in. Windows may tuck it under the ^ next to the clock.'
}

Write-Host "Done. The CLI is $cli\jumpbag.exe. Start a new Claude Code session to pick up the changes."
