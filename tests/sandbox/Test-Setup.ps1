<#
.SYNOPSIS
    Tests jumpbag setup from a release in Windows Sandbox: install, register with clients, the service, an upgrade,
    and removal.

.DESCRIPTION
    The Sandbox has no MCP clients, so the script creates the settings folders VS Code, Cursor and Codex use (setup
    registers every client whose folder exists when none is named), and plants an install in the layout setup used
    before versions\ and current (cli, packs, mcp, tray, and the tray's Run value). Then, from the unzipped release:
      jumpbag setup --service
    and checks: the release is in versions\ with current pointing to it, current is on PATH, the old folders are
    gone, the tray (on in the old install) is kept and starts from current, each settings file names
    current\jumpbag-mcp.exe, the service runs, the MCP server lists its tools, and a plan from a non-elevated process
    asks for an elevated terminal. Before setup, the release's own jumpbag.exe says setup hasn't run. Then:
      jumpbag setup --remove --tray --service   only those two go; the clients and PATH stay
      jumpbag setup                             an upgrade: one version folder, and the tray and service stay off
      jumpbag setup --tray --service            both come back
      jumpbag setup --remove                    the registrations, PATH, the tray, the service and its folder go
    Results go to results\setup.txt.

.PARAMETER Release
    The release zip or unzipped folder (win-x64).

.PARAMETER DisableAppControlInSandbox
    Turns Smart App Control off inside the Sandbox only, which blocks the unsigned release otherwise.
#>
param(
    [Parameter(Mandatory)] [string] $Release,
    [int] $TimeoutMinutes = 15,
    [switch] $DisableAppControlInSandbox
)

$ErrorActionPreference = 'Stop'
$sandbox = Join-Path $env:SystemRoot 'System32\WindowsSandbox.exe'
if (Get-Process -Name 'WindowsSandbox*' -ErrorAction SilentlyContinue) { throw 'A Windows Sandbox is already running; close it first.' }

$stage = Join-Path ([IO.Path]::GetTempPath()) ('jumpbag-setup-test-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$results = Join-Path $stage 'results'
New-Item -ItemType Directory -Force -Path $results | Out-Null
if ($Release -like '*.zip') { Expand-Archive -LiteralPath $Release -DestinationPath (Join-Path $stage 'release') }
else { Copy-Item -Path $Release -Destination (Join-Path $stage 'release') -Recurse }
if (-not (Test-Path (Join-Path $stage 'release\jumpbag.exe'))) { throw 'The release has no jumpbag.exe.' }

$appControl = if ($DisableAppControlInSandbox) {
    "& reg.exe add HKLM\SYSTEM\CurrentControlSet\Control\CI\Policy /v VerifiedAndReputablePolicyState /t REG_DWORD /d 0 /f | Out-Null; & CiTool.exe --refresh --json | Out-Null"
} else { '' }

$run = @'
$ErrorActionPreference = 'Continue'
$out = 'C:\test\results\setup.txt'
function Log([string] $Text) { $Text | Out-File $out -Append -Encoding utf8 }
function Check([string] $Name, [bool] $Ok) { Log ("{0}  {1}" -f $(if ($Ok) { 'PASS' } else { 'FAIL' }), $Name) }
function UserPath { (Get-Item 'HKCU:\Environment').GetValue('Path', '', 'DoNotExpandEnvironmentNames') }
function RunValue { (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -ErrorAction SilentlyContinue).JumpBagTray }
'started' | Out-File 'C:\test\results\started.txt' -Encoding ascii
APPCONTROL
Start-Sleep -Seconds 5

# Copy the release out of the mapped folder, as a user would unzip it.
$release = 'C:\Users\WDAGUtilityAccount\Downloads\jumpbag'
Copy-Item -Path 'C:\test\release' -Destination $release -Recurse
$exe = Join-Path $release 'jumpbag.exe'
$root = Join-Path $env:LOCALAPPDATA 'JumpBag'
$current = Join-Path $root 'current'

$files = @{
    vscode = Join-Path $env:APPDATA 'Code\User\mcp.json'
    cursor = Join-Path $env:USERPROFILE '.cursor\mcp.json'
    codex  = Join-Path $env:USERPROFILE '.codex\config.toml'
}
foreach ($f in $files.Values) { New-Item -ItemType Directory -Force -Path (Split-Path $f) | Out-Null }
# An existing Cursor file with another server, which setup must keep.
'{ "mcpServers": { "other": { "command": "other.exe" } } }' | Out-File $files.cursor -Encoding ascii

# An install in the layout before versions\ and current, which setup replaces.
foreach ($old in 'cli', 'packs\network', 'mcp\20261126-181810', 'tray') { New-Item -ItemType Directory -Force -Path (Join-Path $root $old) | Out-Null }
'old' | Out-File (Join-Path $root 'cli\jumpbag.exe')
'old' | Out-File (Join-Path $root 'mcp\20261126-181810\jumpbag-mcp.exe')
'old' | Out-File (Join-Path $root 'tray\jumpbag-tray.exe')
& cmd.exe /c mklink /J (Join-Path $root 'mcp\current') (Join-Path $root 'mcp\20261126-181810') | Out-Null
Set-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name JumpBagTray -Value ('"' + (Join-Path $root 'tray\jumpbag-tray.exe') + '"')

Log '== jumpbag version, before setup'
$note = & $exe version 2>&1 | Out-String
Log "   $note"
Check 'a copy setup did not install says setup has not run' ($note -match "isn't set up yet")

Log '== jumpbag setup --service'
$said = & $exe setup --service *>&1 | Out-String
$said -split "`r?`n" | ForEach-Object { Log "   $_" }
Check 'setup exit code 0' ($LASTEXITCODE -eq 0)
Check 'setup says the tray was on already' ($said -match 'It was on already')

$versions = @(Get-ChildItem (Join-Path $root 'versions') -Directory -ErrorAction SilentlyContinue)
$target = (Get-Item $current -ErrorAction SilentlyContinue).Target
Check "one version installed ($($versions.Name -join ', '))" ($versions.Count -eq 1)
Check "current points to it ($target)" ($versions.Count -eq 1 -and "$target".TrimEnd('\') -eq $versions[0].FullName)
Check 'CLI, packs and skill in current' ((Test-Path "$current\jumpbag.exe") -and (Test-Path "$current\packs\network\pack.yaml") -and (Test-Path "$current\skill\jumpbag\SKILL.md"))
Check 'current is on the user PATH' ((UserPath) -split ';' -contains $current)
foreach ($old in 'cli', 'packs', 'mcp', 'tray') { Check "old folder $old removed" (-not (Test-Path (Join-Path $root $old))) }
Check "the tray, on before, starts at sign-in from current ($(RunValue))" ((RunValue) -eq ('"' + "$current\jumpbag-tray.exe" + '"'))
Start-Sleep -Seconds 5
Check 'the tray is running' ([bool] (Get-Process jumpbag-tray -ErrorAction SilentlyContinue))

$server = "$current\jumpbag-mcp.exe"
$vscode = Get-Content $files.vscode -Raw | ConvertFrom-Json
Check 'VS Code names the server' ($vscode.servers.jumpbag.command -eq $server -and $vscode.servers.jumpbag.type -eq 'stdio')
$cursor = Get-Content $files.cursor -Raw | ConvertFrom-Json
Check 'Cursor names the server' ($cursor.mcpServers.jumpbag.command -eq $server)
Check 'Cursor kept the other server' ($cursor.mcpServers.other.command -eq 'other.exe')
Check 'Cursor backup kept' (Test-Path ($files.cursor + '.jumpbag-backup'))
$codex = Get-Content $files.codex -Raw
Check 'Codex names the server' ($codex -match [regex]::Escape("command = '$server'"))

$service = Get-Service JumpBag -ErrorAction SilentlyContinue
Check "service running ($($service.Status))" ($service.Status -eq 'Running')
Check 'service packs installed' (Test-Path (Join-Path $env:ProgramFiles 'JumpBag\packs\network\pack.yaml'))
$owner = (Get-Acl (Join-Path $env:ProgramFiles 'JumpBag\service\jumpbag-service.exe')).Owner
Check "service files owned by Administrators ($owner)" ($owner -like '*Administrators')

# The MCP server answers a plain client.
$init = '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}'
$list = '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'
$psi = New-Object Diagnostics.ProcessStartInfo $server
$psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.UseShellExecute = $false
$p = [Diagnostics.Process]::Start($psi)
$p.StandardInput.WriteLine($init); $p.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}'); $p.StandardInput.WriteLine($list); $p.StandardInput.Flush()
$lines = @(); $deadline = (Get-Date).AddSeconds(30)
while ($lines.Count -lt 2 -and (Get-Date) -lt $deadline) { $line = $p.StandardOutput.ReadLine(); if ($line) { $lines += $line } }
$p.Kill(); $p.WaitForExit(5000) | Out-Null
$tools = if ($lines.Count -ge 2) { (($lines[1] | ConvertFrom-Json).result.tools).Count } else { 0 }
Check "MCP server lists its tools ($tools)" ($tools -ge 35)

# A plan from a non-elevated process says admin actions need an elevated terminal.
$planOut = 'C:\test\results\plan.txt'
& runas.exe /trustlevel:0x20000 "cmd /c `"$current\jumpbag.exe`" plan repair.sfc > `"$planOut`" 2>&1"
Start-Sleep -Seconds 15
$plan = Get-Content $planOut -Raw -ErrorAction SilentlyContinue
Log "   plan: $plan"
Check 'non-elevated plan asks for an elevated terminal' ($plan -match 'elevated terminal')

Log '== jumpbag version, after setup'
$note = & $exe version 2>&1 | Out-String
Check "the same version says nothing more ($($note.Trim()))" ($note -notmatch 'setup')

Log '== jumpbag setup --remove --tray --service (only those)'
& "$current\jumpbag.exe" setup --remove --tray --service *>&1 | ForEach-Object { Log "   $_" }
Check 'remove of the tray and service exit code 0' ($LASTEXITCODE -eq 0)
Check 'the tray no longer starts at sign-in' (-not (RunValue))
Check 'the tray is stopped' (-not (Get-Process jumpbag-tray -ErrorAction SilentlyContinue))
Check 'service removed' (-not (Get-Service JumpBag -ErrorAction SilentlyContinue))
Check 'VS Code still registered' ((Get-Content $files.vscode -Raw | ConvertFrom-Json).servers.jumpbag.command -eq $server)
Check 'current still on PATH' ((UserPath) -split ';' -contains $current)

Log '== jumpbag setup again (an upgrade, nothing asked for)'
Start-Sleep -Seconds 1
$said = & $exe setup *>&1 | Out-String
$said -split "`r?`n" | ForEach-Object { Log "   $_" }
Check 'second setup exit code 0' ($LASTEXITCODE -eq 0)
$versions = @(Get-ChildItem (Join-Path $root 'versions') -Directory -ErrorAction SilentlyContinue)
$target = (Get-Item $current -ErrorAction SilentlyContinue).Target
Check "the earlier version was removed ($($versions.Name -join ', '))" ($versions.Count -eq 1 -and "$target".TrimEnd('\') -eq $versions[0].FullName)
Check 'current is on PATH once' (@((UserPath) -split ';' | Where-Object { $_ -eq $current }).Count -eq 1)
Check 'the tray stays off' (-not (RunValue) -and -not (Get-Process jumpbag-tray -ErrorAction SilentlyContinue))
Check 'the service stays off' (-not (Get-Service JumpBag -ErrorAction SilentlyContinue))
Check 'setup names --tray and --service as optional' ($said -match 'setup --tray' -and $said -match 'setup --service')

Log '== jumpbag setup --tray --service'
Start-Sleep -Seconds 1
& $exe setup --tray --service *>&1 | ForEach-Object { Log "   $_" }
Check 'third setup exit code 0' ($LASTEXITCODE -eq 0)
Check "the tray starts at sign-in again ($(RunValue))" ((RunValue) -eq ('"' + "$current\jumpbag-tray.exe" + '"'))
Start-Sleep -Seconds 5
Check 'the tray is running again' ([bool] (Get-Process jumpbag-tray -ErrorAction SilentlyContinue))
Check 'service running again' ((Get-Service JumpBag -ErrorAction SilentlyContinue).Status -eq 'Running')

Log '== jumpbag setup --remove (everything)'
& "$current\jumpbag.exe" setup --remove *>&1 | ForEach-Object { Log "   $_" }
Check 'remove exit code 0' ($LASTEXITCODE -eq 0)
Check 'VS Code unregistered' (-not ((Get-Content $files.vscode -Raw | ConvertFrom-Json).servers.PSObject.Properties.Name -contains 'jumpbag'))
$cursor = Get-Content $files.cursor -Raw | ConvertFrom-Json
Check 'Cursor unregistered, other kept' (-not ($cursor.mcpServers.PSObject.Properties.Name -contains 'jumpbag') -and $cursor.mcpServers.other.command -eq 'other.exe')
Check 'Codex unregistered' (-not ((Get-Content $files.codex -Raw) -match 'mcp_servers.jumpbag'))
Check 'current is off PATH' (-not ((UserPath) -split ';' -contains $current))
Check 'the tray no longer starts at sign-in' (-not (RunValue))
Check 'the tray is stopped' (-not (Get-Process jumpbag-tray -ErrorAction SilentlyContinue))
Check 'service removed' (-not (Get-Service JumpBag -ErrorAction SilentlyContinue))
Check 'machine folder removed' (-not (Test-Path (Join-Path $env:ProgramFiles 'JumpBag')))

'done' | Out-File 'C:\test\results\done.txt' -Encoding ascii
shutdown.exe /s /t 5
'@
$run = $run.Replace('APPCONTROL', $appControl)

$wsb = @"
<Configuration>
  <VGpu>Disable</VGpu>
  <Networking>Enable</Networking>
  <MemoryInMB>4096</MemoryInMB>
  <MappedFolders>
    <MappedFolder>
      <HostFolder>$stage</HostFolder>
      <SandboxFolder>C:\test</SandboxFolder>
      <ReadOnly>false</ReadOnly>
    </MappedFolder>
  </MappedFolders>
  <LogonCommand>
    <Command>powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\test\run.ps1</Command>
  </LogonCommand>
</Configuration>
"@

# Without a byte-order mark: Windows Sandbox ignores a configuration that has one.
$noBom = New-Object System.Text.UTF8Encoding($false)
[IO.File]::WriteAllText((Join-Path $stage 'run.ps1'), $run, $noBom)
[IO.File]::WriteAllText((Join-Path $stage 'setup.wsb'), $wsb, $noBom)

Start-Process -FilePath $sandbox -ArgumentList "`"$(Join-Path $stage 'setup.wsb')`""
$done = Join-Path $results 'done.txt'
$deadline = (Get-Date).AddMinutes($TimeoutMinutes)
while (-not (Test-Path $done) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 10 }

$report = Join-Path $results 'setup.txt'
if (Test-Path $report) { Get-Content $report }
if (-not (Test-Path $done)) { Write-Warning "The Sandbox didn't finish within $TimeoutMinutes minutes. Results so far: $results"; exit 1 }
$failures = @(Get-Content $report | Where-Object { $_ -like 'FAIL*' }).Count
Write-Host "$failures check(s) failed. Results: $results"
exit $(if ($failures -eq 0) { 0 } else { 1 })
