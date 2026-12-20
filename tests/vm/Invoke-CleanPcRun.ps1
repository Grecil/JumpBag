<#
.SYNOPSIS
    The clean-PC run: a JumpBag release zip on a freshly installed Windows 11, set up and used the way a person
    would, signed in and without administrator rights.

.DESCRIPTION
    1. Restores the VM's "clean" checkpoint (New-CleanVm.ps1), pauses Windows Update (as Invoke-TweakToolsInVm.ps1
       does, so the image's missing updates don't fill the drive) and turns on automatic sign-in. -SmartAppControl
       also turns Smart App Control on (the image has it in evaluation mode).
    2. Copies the zip into the test account's Downloads with the mark a browser download gets (Internet zone).
    3. Restarts into a signed-in desktop. As that user, without administrator rights (a scheduled task in the
       signed-in session), it unzips the release the way File Explorer's "Extract all" does and runs:
       jumpbag setup (timed), jumpbag on PATH as a new terminal would find it, checkup, plan / run / undo of
       explorer.file-extensions.show, and the journal. -ClaudeCode first installs Claude Code with Anthropic's
       installer, so setup registers it and a person can sign in for the human step. -VsCode then installs
       VS Code with winget and runs 'jumpbag setup vscode' before and after opening VS Code once. -Cursor does
       the same for Cursor, then opens it again to see whether it starts JumpBag's MCP server (in a small VM,
       Cursor's own MCP host can time out before it starts any server). -Codex installs the VC++ runtime as
       administrator and the Codex CLI from its GitHub release, runs it once, registers it and asks Codex to
       list its MCP servers.
    4. Saves each step's output, and pictures of the VM's screen, to -Results.
    5. Turns the VM off, unless -LeaveRunning (for the human step: open it in Hyper-V Manager).

    Needs administrator rights (Hyper-V) and the VM's credential.txt. Nothing runs on this PC itself.

.EXAMPLE
    .\Invoke-CleanPcRun.ps1 -Zip ..\..\artifacts\release\jumpbag-0.1.0-win-x64.zip -SmartAppControl
    .\Invoke-CleanPcRun.ps1 -Zip ..\..\artifacts\release\jumpbag-0.1.0-win-x64.zip -ClaudeCode -VsCode -LeaveRunning
    .\Invoke-CleanPcRun.ps1 -Zip ..\..\artifacts\release\jumpbag-0.1.0-win-x64.zip -Cursor -Codex
#>
param(
    [Parameter(Mandatory)] [string] $Zip,
    [string] $VMName = 'jumpbag-clean',
    [string] $CredentialFile = (Join-Path $(if (Test-Path 'D:\VMs') { 'D:\VMs' } else { "$env:USERPROFILE\VMs" }) 'jumpbag-clean\credential.txt'),
    # Default: artifacts\clean-pc-results\<time> in the repository.
    [string] $Results,
    [switch] $SmartAppControl,
    [switch] $ClaudeCode,
    [switch] $VsCode,
    [switch] $Cursor,
    [switch] $Codex,
    [switch] $LeaveRunning,
    [int] $TimeoutMinutes = 40
)

$ErrorActionPreference = 'Stop'
if (-not $Results) { $Results = Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) "artifacts\clean-pc-results\$(Get-Date -Format yyyyMMdd-HHmmss)$(if ($SmartAppControl) { '-sac' })" }
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this elevated (or through jumpbag exec): Hyper-V needs administrator rights.' }
$Zip = (Resolve-Path -LiteralPath $Zip).Path
if (Get-Process -Name 'WindowsSandbox*' -ErrorAction SilentlyContinue) { throw 'A Windows Sandbox is running: close it first. It and the VM together need more memory than most PCs have.' }
New-Item -ItemType Directory -Force -Path $Results | Out-Null
$vmDrive = Split-Path -Qualifier (Get-VM -Name $VMName).Path
function Get-FreeGB { [math]::Round((Get-PSDrive ($vmDrive.TrimEnd(':'))).Free / 1GB, 1) }
# If this PC sleeps, the VM pauses with it and the waits below run out: keep it awake until this script ends.
if (-not ('VmRun.Power' -as [type])) {
    Add-Type -Namespace VmRun -Name Power -MemberDefinition '[DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint flags);'
}
[void][VmRun.Power]::SetThreadExecutionState([uint32]2147483649)   # ES_CONTINUOUS | ES_SYSTEM_REQUIRED

$lines = Get-Content -LiteralPath $CredentialFile
$user = ($lines | Where-Object { $_ -like 'user: *' }) -replace '^user: ', ''
$password = ($lines | Where-Object { $_ -like 'password: *' }) -replace '^password: ', ''
$credential = New-Object Management.Automation.PSCredential($user, (ConvertTo-SecureString $password -AsPlainText -Force))

function Wait-Guest([scriptblock] $Ready, [int] $Minutes = 10) {
    $deadline = (Get-Date).AddMinutes($Minutes)
    while ((Get-Date) -lt $deadline) {
        try { if (Invoke-Command -VMName $VMName -Credential $credential -ScriptBlock $Ready -ErrorAction Stop) { return } } catch { }
        Start-Sleep -Seconds 10
    }
    throw "The VM wasn't ready within $Minutes minutes."
}

# A picture of the VM's screen, from Hyper-V's thumbnail of it (16-bit RGB565, at the guest's resolution).
function Save-Screen([string] $Name) {
    try {
        Add-Type -AssemblyName System.Drawing
        $ns = 'root\virtualization\v2'
        $vm = Get-WmiObject -Namespace $ns -Class Msvm_ComputerSystem -Filter "ElementName='$VMName'"
        $settings = $vm.GetRelated('Msvm_VirtualSystemSettingData') | Where-Object { $_.VirtualSystemType -eq 'Microsoft:Hyper-V:System:Realized' }
        $video = $vm.GetRelated('Msvm_VideoHead') | Select-Object -First 1
        $width = [int]$video.CurrentHorizontalResolution; $height = [int]$video.CurrentVerticalResolution
        $service = Get-WmiObject -Namespace $ns -Class Msvm_VirtualSystemManagementService
        $image = $service.GetVirtualSystemThumbnailImage($settings, $width, $height).ImageData
        $bitmap = New-Object Drawing.Bitmap $width, $height, ([Drawing.Imaging.PixelFormat]::Format16bppRgb565)
        $data = $bitmap.LockBits((New-Object Drawing.Rectangle 0, 0, $width, $height), [Drawing.Imaging.ImageLockMode]::WriteOnly, $bitmap.PixelFormat)
        [Runtime.InteropServices.Marshal]::Copy([byte[]]$image, 0, $data.Scan0, [Math]::Min($image.Length, $data.Stride * $height))
        $bitmap.UnlockBits($data)
        $bitmap.Save((Join-Path $Results "$Name.png"), [Drawing.Imaging.ImageFormat]::Png)
        $bitmap.Dispose()
    }
    catch { Write-Warning "No picture of the screen ($Name): $($_.Exception.Message)" }
}

Write-Host "== clean-PC run in ${VMName}: restoring 'clean'"
Stop-VM -Name $VMName -TurnOff -Force -ErrorAction SilentlyContinue
Restore-VMSnapshot -VMName $VMName -Name 'clean' -Confirm:$false
# With -LeaveRunning the VM must not come back when this PC restarts: once its update pause ends it fills the drive.
Set-VM -Name $VMName -AutomaticStartAction Nothing
if ((Get-FreeGB) -lt 15) { throw "$vmDrive has $(Get-FreeGB) GB free; a run can write 15 GB or more. Free some space first." }
Start-VM -Name $VMName
Wait-Guest { $true }

$session = New-PSSession -VMName $VMName -Credential $credential
try {
    Invoke-Command -Session $session -ScriptBlock {
        param($User, $Password, $Sac)
        $winlogon = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
        Set-ItemProperty $winlogon AutoAdminLogon '1'
        Set-ItemProperty $winlogon DefaultUserName $User
        Set-ItemProperty $winlogon DefaultPassword $Password
        Set-ItemProperty $winlogon DefaultDomainName '.'
        Remove-ItemProperty $winlogon AutoLogonCount -ErrorAction SilentlyContinue
        # See Invoke-TweakToolsInVm.ps1: the image's missing cumulative updates would fill the VM's drive.
        $ux = 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings'
        $start = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        $end = (Get-Date).ToUniversalTime().AddDays(7).ToString('yyyy-MM-ddTHH:mm:ssZ')
        foreach ($name in 'PauseUpdatesStartTime', 'PauseFeatureUpdatesStartTime', 'PauseQualityUpdatesStartTime') { Set-ItemProperty $ux $name $start }
        foreach ($name in 'PauseUpdatesExpiryTime', 'PauseFeatureUpdatesEndTime', 'PauseQualityUpdatesEndTime') { Set-ItemProperty $ux $name $end }
        Stop-Service wuauserv, UsoSvc -Force -ErrorAction SilentlyContinue
        # Smart App Control: 0 off, 1 on, 2 evaluation. Turning it on takes effect at the restart below.
        if ($Sac) { Set-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy' VerifiedAndReputablePolicyState 1 -Type DWord }
        Remove-Item C:\CleanPc -Recurse -Force -ErrorAction SilentlyContinue
        New-Item -ItemType Directory -Force -Path C:\CleanPc\out | Out-Null
    } -ArgumentList $user, $password, $SmartAppControl.IsPresent   # not [bool]$x: in an argument list that's the text "[bool]False", which is true
    $downloads = "C:\Users\$user\Downloads"
    Invoke-Command -Session $session -ScriptBlock { param($d) New-Item -ItemType Directory -Force -Path $d | Out-Null } -ArgumentList $downloads
    Copy-Item -ToSession $session -Path $Zip -Destination $downloads
    # The mark a browser puts on a download, which Windows carries to the files "Extract all" unpacks.
    Invoke-Command -Session $session -ScriptBlock {
        param($File, $User)
        Set-Content -LiteralPath $File -Stream Zone.Identifier -Value "[ZoneTransfer]`r`nZoneId=3`r`nHostUrl=https://github.com/" -Encoding Ascii
        $acl = Get-Acl -LiteralPath $File
        $acl.SetOwner((New-Object Security.Principal.NTAccount $User))
        Set-Acl -LiteralPath $File -AclObject $acl
    } -ArgumentList (Join-Path $downloads (Split-Path $Zip -Leaf)), $user
    # Codex needs the VC++ runtime, which a clean Windows lacks and winget can't install for one user (its Codex
    # package fails on that dependency without administrator rights). Install it the way a developer PC has it.
    if ($Codex) {
        Invoke-Command -Session $session -ScriptBlock {
            Invoke-WebRequest https://aka.ms/vs/17/release/vc_redist.x64.exe -OutFile C:\CleanPc\vc_redist.x64.exe -UseBasicParsing
            Start-Process C:\CleanPc\vc_redist.x64.exe -ArgumentList '/install', '/quiet', '/norestart' -Wait
        }
    }
}
finally { Remove-PSSession $session }

# What runs as the signed-in user. Each step's output, exit code and time go to C:\CleanPc\out\<step>.txt.
$guestScript = @'
param([string] $Zip, [switch] $Sac, [switch] $ClaudeCode, [switch] $VsCode, [switch] $Cursor, [switch] $Codex)
$out = 'C:\CleanPc\out'
# This script was started with scripts allowed, which programs inherit. A person's PC has Windows' default, which blocks them.
Remove-Item Env:PSExecutionPolicyPreference -ErrorAction SilentlyContinue
function Step([string] $Name, [scriptblock] $Body) {
    $global:LASTEXITCODE = $null
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try { $text = & $Body 2>&1 | Out-String -Width 250; $code = $global:LASTEXITCODE }
    catch { $text = "THREW: $($_.Exception.GetType().FullName): $($_.Exception.Message)"; $code = 'threw' }
    $watch.Stop()
    $header = "== ${Name}: exit $code, $([math]::Round($watch.Elapsed.TotalSeconds, 1)) s"
    Set-Content -LiteralPath (Join-Path $out "$Name.txt") -Value "$header`r`n$text" -Encoding UTF8
    $text
}
function Refresh-Path { $env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User') }

$folder = Join-Path (Split-Path $Zip) ([IO.Path]::GetFileNameWithoutExtension($Zip))
Step '01-unzip' {
    # File Explorer's "Extract all": the Shell copies out of the zip and carries the download mark to every file.
    New-Item -ItemType Directory -Force -Path $folder | Out-Null
    $shell = New-Object -ComObject Shell.Application
    $shell.Namespace($folder).CopyHere($shell.Namespace($Zip).Items(), 4 + 16 + 1024)
    # CopyHere returns at once: wait until the file count stops growing.
    $deadline = (Get-Date).AddMinutes(5)
    $count = -1
    do {
        Start-Sleep 3
        $previous = $count
        $count = @(Get-ChildItem $folder -Recurse -File -ErrorAction SilentlyContinue).Count
    } while (($count -eq 0 -or $count -ne $previous) -and (Get-Date) -lt $deadline)
    $exe = Get-ChildItem $folder -Recurse -Filter jumpbag.exe | Select-Object -First 1
    "jumpbag.exe: $($exe.FullName)"
    "files: $((Get-ChildItem $folder -Recurse -File).Count)"
    "download mark on jumpbag.exe: $((Get-Content -LiteralPath $exe.FullName -Stream Zone.Identifier -ErrorAction SilentlyContinue) -join ' | ')"
    "Smart App Control state: $((Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy' -ErrorAction SilentlyContinue).VerifiedAndReputablePolicyState) (0 off, 1 on, 2 evaluation)"
}
$exe = (Get-ChildItem $folder -Recurse -Filter jumpbag.exe | Select-Object -First 1).FullName
Set-Location (Split-Path $exe)

if ($ClaudeCode) {
    Step '02-claude-code-install' { Invoke-RestMethod https://claude.ai/install.ps1 | Invoke-Expression }
    Refresh-Path
    $env:Path += ";$env:USERPROFILE\.local\bin"
    Step '03-claude-version' { claude --version }
}

$sw = [Diagnostics.Stopwatch]::StartNew()
Step '04-setup' { & $exe setup }
"setup took $([math]::Round($sw.Elapsed.TotalSeconds, 1)) s" | Add-Content (Join-Path $out '04-setup.txt')

if ($Sac) {
    Step '05-sac-start' {
        try { $p = Start-Process -FilePath $exe -ArgumentList 'version' -PassThru -Wait -WindowStyle Hidden; "started; exit $($p.ExitCode)" }
        catch { "Start-Process: $($_.Exception.Message)" }
    }
    Step '06-codeintegrity-events' {
        Get-WinEvent -LogName 'Microsoft-Windows-CodeIntegrity/Operational' -MaxEvents 15 -ErrorAction SilentlyContinue |
            Select-Object TimeCreated, Id, @{ n = 'Message'; e = { $_.Message.Substring(0, [Math]::Min(400, $_.Message.Length)) } } | Format-List
    }
    # Open the folder and run jumpbag.exe from File Explorer, as a person would, so the screen shows what they see.
    Start-Process explorer.exe (Split-Path $exe)
    Start-Sleep 4
    'launching' | Set-Content (Join-Path $out 'launching.txt')
    Start-Sleep 3
    try { Start-Process -FilePath $exe -ArgumentList 'setup' } catch { $_.Exception.Message | Add-Content (Join-Path $out '05-sac-start.txt') }
    # Time for the host to take pictures of whatever Windows shows.
    Start-Sleep 20
    'done' | Set-Content (Join-Path $out 'done.txt')
    return
}

Refresh-Path
Step '07-path' {
    "jumpbag on PATH: $((Get-Command jumpbag -ErrorAction SilentlyContinue).Source)"
    "user PATH entries mentioning JumpBag: $(([Environment]::GetEnvironmentVariable('Path', 'User') -split ';' | Where-Object { $_ -match 'JumpBag' }) -join '; ')"
    jumpbag version
}
Step '08-checkup' { jumpbag checkup }
Step '09-plan' { jumpbag plan explorer.file-extensions.show }
Step '10-run' { jumpbag run explorer.file-extensions.show }
$runText = Get-Content (Join-Path $out '10-run.txt') -Raw
$entry = [regex]::Match($runText, '\d{8}-\d{6}-[0-9a-f]{6}').Value
Step '11-after-run' { "HideFileExt = $((Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced').HideFileExt) (entry $entry)" }
# Undoing an auto-undo action needs no --yes. Undoing it again should say it's already undone (exit 1).
Step '12-undo' { jumpbag undo $entry }
Step '13-undo-again' { jumpbag undo $entry }
Step '14-after-undo' { "HideFileExt = $((Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced').HideFileExt)" }
# An action that needs one of Windows' own PowerShell modules, which the default script policy blocks when JumpBag doesn't allow them.
Step '14b-run-with-module' { jumpbag run printers.default.set "printer=Microsoft Print to PDF" --yes }
$moduleEntry = [regex]::Match((Get-Content (Join-Path $out '14b-run-with-module.txt') -Raw), '\d{8}-\d{6}-[0-9a-f]{6}').Value
Step '14c-undo-with-module' { "script policy: $(Get-ExecutionPolicy)"; jumpbag undo $moduleEntry --yes }
Step '15-journal' { jumpbag journal --last 5 }

if ($VsCode) {
    Step '16-vscode-install' { winget install -e --id Microsoft.VisualStudioCode --scope user --silent --accept-source-agreements --accept-package-agreements --disable-interactivity }
    Refresh-Path
    # A silent install doesn't open VS Code, so its settings folder isn't there yet and setup says to open it once.
    Step '17-setup-vscode-before-open' { jumpbag setup vscode }
    Step '17b-open-vscode-once' {
        Start-Process "$env:LOCALAPPDATA\Programs\Microsoft VS Code\Code.exe"
        $deadline = (Get-Date).AddSeconds(90)
        while (-not (Test-Path "$env:APPDATA\Code\User") -and (Get-Date) -lt $deadline) { Start-Sleep 2 }
        "Code\User after opening: $(Test-Path "$env:APPDATA\Code\User")"
        Start-Sleep 5
        Get-Process Code -ErrorAction SilentlyContinue | Stop-Process -Force
    }
    Step '17c-setup-vscode' { jumpbag setup vscode }
    Step '18-vscode-config' {
        foreach ($f in "$env:APPDATA\Code\User\mcp.json", "$env:APPDATA\Code\User\settings.json") {
            if (Test-Path $f) { "== $f"; Get-Content $f -Raw } else { "== $f (none)" }
        }
    }
}

if ($Cursor) {
    Step '19-cursor-install' { winget install -e --id Anysphere.Cursor --scope user --silent --accept-source-agreements --accept-package-agreements --disable-interactivity }
    Refresh-Path
    $cursorExe = "$env:LOCALAPPDATA\Programs\cursor\Cursor.exe"
    # Like VS Code, Cursor makes its settings folder (~\.cursor) the first time it opens.
    Step '19b-setup-cursor-before-open' { jumpbag setup cursor }
    Step '19c-open-cursor-once' {
        "Cursor.exe: $(Test-Path $cursorExe)"
        Start-Process $cursorExe
        $deadline = (Get-Date).AddSeconds(90)
        while (-not (Test-Path "$env:USERPROFILE\.cursor") -and (Get-Date) -lt $deadline) { Start-Sleep 2 }
        ".cursor after opening: $(Test-Path "$env:USERPROFILE\.cursor")"
        Start-Sleep 5
        Get-Process Cursor -ErrorAction SilentlyContinue | Stop-Process -Force
    }
    Step '19d-setup-cursor' { jumpbag setup cursor }
    # Cursor starts the servers in ~\.cursor\mcp.json when it opens: does jumpbag-mcp run under it?
    Step '19e-cursor-starts-server' {
        Start-Process $cursorExe
        $deadline = (Get-Date).AddSeconds(90)
        $mcp = $null
        while (-not $mcp -and (Get-Date) -lt $deadline) { Start-Sleep 3; $mcp = @(Get-CimInstance Win32_Process -Filter "Name = 'jumpbag-mcp.exe'") }
        if ($mcp) {
            foreach ($p in $mcp) {
                $parent = Get-CimInstance Win32_Process -Filter "ProcessId = $($p.ParentProcessId)"
                "jumpbag-mcp.exe is running ($($p.ExecutablePath)), started by $($parent.Name): $($parent.CommandLine)"
            }
        }
        else { 'jumpbag-mcp.exe did not start within 90 s' }
        Get-ChildItem "$env:APPDATA\Cursor\logs" -Recurse -File -ErrorAction SilentlyContinue |
            Select-String -Pattern 'jumpbag' -SimpleMatch | Select-Object -First 15 | ForEach-Object { "$($_.Filename): $($_.Line.Trim())" }
        Get-Process Cursor -ErrorAction SilentlyContinue | Stop-Process -Force
    }
    Step '19f-cursor-config' { $f = "$env:USERPROFILE\.cursor\mcp.json"; if (Test-Path $f) { Get-Content $f -Raw } else { "$f (none)" } }
}

if ($Codex) {
    # From its GitHub release: winget's OpenAI.Codex fails for a standard user (see the VC++ runtime above).
    $codexDir = "$env:LOCALAPPDATA\Programs\codex"
    Step '20-codex-install' {
        $zip = "$env:USERPROFILE\Downloads\codex-x86_64-pc-windows-msvc.exe.zip"
        Invoke-WebRequest https://github.com/openai/codex/releases/latest/download/codex-x86_64-pc-windows-msvc.exe.zip -OutFile $zip -UseBasicParsing
        Expand-Archive $zip $codexDir -Force
        # The zip holds helper programs too; the CLI is the one named for the platform.
        Move-Item "$codexDir\codex-x86_64-pc-windows-msvc.exe" "$codexDir\codex.exe" -Force
        Get-ChildItem $codexDir -File | ForEach-Object Name
    }
    Refresh-Path
    $env:Path += ";$codexDir"
    Step '20b-setup-codex-before-first-run' { jumpbag setup codex }
    # Codex makes ~\.codex the first time it runs; a person runs it once to sign in.
    Step '20c-codex-first-run' {
        "codex: $((Get-Command codex -ErrorAction SilentlyContinue).Source)"
        codex --version
        codex login status
        ".codex after running it: $(Test-Path "$env:USERPROFILE\.codex")"
    }
    Step '20d-setup-codex' { jumpbag setup codex }
    Step '20e-codex-mcp-list' { codex mcp list; codex mcp get jumpbag }
    Step '20f-codex-config' { $f = "$env:USERPROFILE\.codex\config.toml"; if (Test-Path $f) { Get-Content $f -Raw } else { "$f (none)" } }
}
'done' | Set-Content (Join-Path $out 'done.txt')
'@

Write-Host '== restarting into a signed-in desktop'
$booted = Invoke-Command -VMName $VMName -Credential $credential -ScriptBlock { (Get-CimInstance Win32_OperatingSystem).LastBootUpTime }
try { Invoke-Command -VMName $VMName -Credential $credential -ScriptBlock { Restart-Computer -Force } } catch { }
$signedIn = [scriptblock]::Create("((Get-CimInstance Win32_OperatingSystem).LastBootUpTime -gt [datetime]'$($booted.ToString('o'))') -and [bool](Get-Process explorer -ErrorAction SilentlyContinue)")
Wait-Guest $signedIn -Minutes 15
Start-Sleep -Seconds 20
Save-Screen '00-desktop'

Write-Host '== running as the signed-in user, without administrator rights'
$guestZip = "C:\Users\$user\Downloads\$(Split-Path $Zip -Leaf)"
Invoke-Command -VMName $VMName -Credential $credential -ScriptBlock {
    param($Script, $User, $GuestZip, $Sac, $ClaudeCode, $VsCode, $Cursor, $Codex)
    Set-Content -LiteralPath C:\CleanPc\run.ps1 -Value $Script -Encoding UTF8
    $arguments = "-NoProfile -ExecutionPolicy Bypass -File C:\CleanPc\run.ps1 -Zip `"$GuestZip`""
    if ($Sac) { $arguments += ' -Sac' }
    if ($ClaudeCode) { $arguments += ' -ClaudeCode' }
    if ($VsCode) { $arguments += ' -VsCode' }
    if ($Cursor) { $arguments += ' -Cursor' }
    if ($Codex) { $arguments += ' -Codex' }
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $arguments -WorkingDirectory "C:\Users\$User"
    $principal = New-ScheduledTaskPrincipal -UserId $User -LogonType Interactive -RunLevel Limited
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Hours 2)
    Register-ScheduledTask -TaskName 'JumpBagCleanPc' -Action $action -Principal $principal -Settings $settings -Force | Out-Null
    Start-ScheduledTask -TaskName 'JumpBagCleanPc'
} -ArgumentList $guestScript, $user, $guestZip, $SmartAppControl.IsPresent, $ClaudeCode.IsPresent, $VsCode.IsPresent, $Cursor.IsPresent, $Codex.IsPresent

$deadline = (Get-Date).AddMinutes($TimeoutMinutes)
$done = $false
$pictured = $false
while (-not $done -and (Get-Date) -lt $deadline) {
    # With Smart App Control on, watch closely: the block notice shows for a few seconds after the launch.
    if ($SmartAppControl -and -not $pictured) {
        Start-Sleep -Seconds 2
        $state = $null
        try { $state = Invoke-Command -VMName $VMName -Credential $credential -ScriptBlock { [pscustomobject]@{ Launching = Test-Path C:\CleanPc\out\launching.txt; Done = Test-Path C:\CleanPc\out\done.txt } } -ErrorAction Stop } catch { }
        if ($state.Done) { $done = $true; continue }
        if ($state.Launching) {
            foreach ($i in 1..6) { Start-Sleep -Seconds 2; Save-Screen "05-sac-$i" }
            $pictured = $true
        }
        continue
    }
    Start-Sleep -Seconds 20
    if ((Get-FreeGB) -lt 2) {
        Stop-VM -Name $VMName -TurnOff -Force
        throw "$vmDrive is nearly full ($(Get-FreeGB) GB free): the VM was turned off before Hyper-V paused it. Restore 'clean' to get the space back."
    }
    try { $done = Invoke-Command -VMName $VMName -Credential $credential -ScriptBlock { Test-Path C:\CleanPc\out\done.txt } -ErrorAction Stop } catch { }
}
Start-Sleep -Seconds 10
Save-Screen '99-end'

$session = New-PSSession -VMName $VMName -Credential $credential
try { Copy-Item -FromSession $session -Path 'C:\CleanPc\out\*' -Destination $Results -Recurse -Force }
finally { Remove-PSSession $session }
if (-not $LeaveRunning) { Stop-VM -Name $VMName -TurnOff -Force }

if (-not $done) { throw "Not finished within $TimeoutMinutes minutes; what it wrote is in $Results." }
Write-Host "Done: $Results$(if ($LeaveRunning) { " (the VM is still running and signed in: open it in Hyper-V Manager)" })"
