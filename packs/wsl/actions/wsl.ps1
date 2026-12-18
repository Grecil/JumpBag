# WSL: distros and the features WSL needs. wsl.exe is reached only through the engine's
# Invoke-WslManagement, which runs fixed management operations (packs can't run Linux commands).
# The registry is only read; .wslconfig changes are declarative (set_wsl_config) and done by the core.

$LxssKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Lxss'

# A distro as the registry describes it, or $null. WSL's service writes this key; it is only read here.
function Get-Distro {
    param([string] $Name)
    foreach ($key in @(Get-ChildItem -LiteralPath $LxssKey -ErrorAction SilentlyContinue)) {
        $p = Get-ItemProperty -LiteralPath $key.PSPath
        if ("$($p.DistributionName)" -eq $Name) {
            $base = "$($p.BasePath)".Replace('\\?\', '')
            $vhd = if ($p.VhdFileName) { "$($p.VhdFileName)" } else { 'ext4.vhdx' }
            return @{
                name     = "$($p.DistributionName)"
                guid     = "$($key.PSChildName)"
                basePath = $base
                disk     = (Join-Path $base $vhd)
                wsl2     = (([int] $p.Flags) -band 8) -ne 0
            }
        }
    }
    return $null
}

function ConvertTo-FolderPath {
    param([string] $Path)
    return $Path.Replace('/', '\').TrimEnd('\')
}

# ----- stop and update -----

function Shutdown {
    $null = Invoke-WslManagement -Operation Shutdown
    return @{ stopped = $true }
}

function TestStopped {
    # Docker Desktop starts WSL again within seconds, so a VM started in the last minute counts as stopped.
    $vm = @(Get-Process -Name vmmemWSL -ErrorAction SilentlyContinue | Where-Object { $_.StartTime -lt (Get-Date).AddMinutes(-1) })
    return $vm.Count -eq 0
}

function UpdateWsl {
    $output = Invoke-WslManagement -Operation Update
    return @{ output = $output }
}

function TestUpdated {
    if (-not (Test-Path -LiteralPath (Join-Path $env:ProgramFiles 'WSL\wsl.exe'))) {
        throw 'The current WSL is still not installed; run wsl --update in a terminal to see why.'
    }
    return $true
}

# ----- default distro -----

function GetDefault {
    $guid = "$((Get-ItemProperty -LiteralPath $LxssKey -ErrorAction SilentlyContinue).DefaultDistribution)"
    $name = ''
    foreach ($key in @(Get-ChildItem -LiteralPath $LxssKey -ErrorAction SilentlyContinue)) {
        if ("$($key.PSChildName)" -eq $guid) {
            $name = "$((Get-ItemProperty -LiteralPath $key.PSPath).DistributionName)"
        }
    }
    return @{ name = $name }
}

function SetDefault {
    param([string] $Name)
    $null = Invoke-WslManagement -Operation SetDefault -Distro $Name
}

function TestDefault {
    param([string] $Name)
    return (GetDefault).name -eq $Name
}

function RestoreDefault {
    param([hashtable] $Captured)
    if ($Captured.name) {
        $null = Invoke-WslManagement -Operation SetDefault -Distro $Captured.name
    }
}

# ----- move -----

function CanMove {
    param([string] $Name, [string] $Location)
    $distro = Get-Distro -Name $Name
    if (-not $distro) { throw "No WSL distro is named '$Name'." }
    if ($Name -like 'docker-desktop*') {
        throw "Docker Desktop manages its own distros. Move its data in Docker Desktop: Settings > Resources > Advanced > Disk image location."
    }
    if (-not $distro.wsl2) { throw "$Name is a WSL 1 distro; only WSL 2 distros can be moved this way." }
    if (-not (Test-Path -LiteralPath $distro.disk)) { throw "$Name's disk is missing ($($distro.disk)), so there's nothing to move." }

    $target = ConvertTo-FolderPath $Location
    if ($target -notmatch '^[A-Za-z]:\\.+') { throw "Give a full folder path on a drive, such as D:\WSL\$Name." }
    if ($target -eq (ConvertTo-FolderPath $distro.basePath)) { throw "$Name is already in $target." }
    if (Test-Path -LiteralPath $target) {
        $inside = @(Get-ChildItem -LiteralPath $target -Force -ErrorAction SilentlyContinue)
        if ($inside.Count -gt 0) { throw "$target isn't empty. Pick a new or empty folder." }
    }

    $drive = Get-PSDrive -Name $target.Substring(0, 1) -ErrorAction SilentlyContinue
    if (-not $drive) { throw "Drive $($target.Substring(0, 2)) doesn't exist." }
    $size = (Get-Item -LiteralPath $distro.disk).Length
    if ($drive.Free -lt ($size * 1.1)) {
        throw "$($target.Substring(0, 2)) has $([math]::Round($drive.Free / 1GB, 1)) GB free and the disk is $([math]::Round($size / 1GB, 1)) GB."
    }
    return $true
}

function Move-DistroTo {
    param([string] $Name, [string] $Location)
    # Moving needs the distro stopped; terminating one that isn't running is harmless.
    $null = Invoke-WslManagement -Operation Terminate -Distro $Name -AllowFailure
    $null = Invoke-WslManagement -Operation Move -Distro $Name -Location $Location
}

function MoveDistro {
    param([string] $Name, [string] $Location)
    Move-DistroTo -Name $Name -Location (ConvertTo-FolderPath $Location)
    return @{ movedTo = (ConvertTo-FolderPath $Location) }
}

function TestMoved {
    param([string] $Name, [string] $Location)
    $distro = Get-Distro -Name $Name
    if (-not $distro) { throw "$Name is no longer registered." }
    if ((ConvertTo-FolderPath $distro.basePath) -ne (ConvertTo-FolderPath $Location)) {
        throw "WSL still has $Name in $($distro.basePath)."
    }
    return (Test-Path -LiteralPath $distro.disk)
}

function MoveBack {
    param([hashtable] $Captured)
    $distro = Get-Distro -Name $Captured.name
    if ($distro -and (ConvertTo-FolderPath $distro.basePath) -ne (ConvertTo-FolderPath $Captured.location)) {
        Move-DistroTo -Name $Captured.name -Location $Captured.location
    }
}

# ----- forget a distro whose disk is gone -----

function CanForget {
    param([string] $Name)
    $distro = Get-Distro -Name $Name
    if (-not $distro) { throw "No WSL distro is named '$Name'." }
    if (-not $distro.wsl2) { throw "$Name is a WSL 1 distro; this only removes WSL 2 distros whose disk is gone." }
    if (Test-Path -LiteralPath $distro.disk) {
        throw "$Name's disk is still at $($distro.disk), and unregistering would delete the distro and everything in it. This action only removes distros whose disk is already gone."
    }
    if (Test-Path -LiteralPath $distro.basePath) {
        $left = @(Get-ChildItem -LiteralPath $distro.basePath -Force -ErrorAction SilentlyContinue)
        if ($left.Count -gt 0) {
            throw "$($distro.basePath) still holds $($left.Count) item(s), and wsl --unregister deletes that folder. Move them somewhere else first."
        }
    }
    return $true
}

function Forget {
    param([string] $Name)
    $null = Invoke-WslManagement -Operation Unregister -Distro $Name
    return @{ forgotten = $Name }
}

function TestForgotten {
    param([string] $Name)
    return $null -eq (Get-Distro -Name $Name)
}

# ----- Windows features -----

function Set-Feature {
    param([string] $Name, [bool] $On)
    $dismArgs = @('/Online', $(if ($On) { '/Enable-Feature' } else { '/Disable-Feature' }), "/FeatureName:$Name", '/NoRestart')
    if ($On) { $dismArgs += '/All' } # also turns on any features it depends on
    $output = (& dism.exe @dismArgs 2>&1 | Out-String).Trim()
    # 3010: done, a restart is needed.
    if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 3010) {
        throw "DISM couldn't turn $Name $(if ($On) { 'on' } else { 'off' }) (exit $LASTEXITCODE): $output"
    }
}

# DISM can't reverse a change that's waiting for a restart (it fails with "The request is not supported").
function CanSetFeature {
    param([string] $Feature, [string] $State)
    $info = (& dism.exe /Online /English /Get-FeatureInfo "/FeatureName:$Feature" 2>&1 | Out-String)
    $pending = [regex]::Match($info, '(?m)^State : (Enable|Disable) Pending')
    if ($pending.Success -and (($pending.Groups[1].Value -eq 'Enable') -ne ($State -eq 'on'))) {
        $was = if ($pending.Groups[1].Value -eq 'Enable') { 'on' } else { 'off' }
        throw "$Feature is still being turned $was, which finishes when Windows restarts. Restart, then turn it $State."
    }
    return $true
}

function SetFeature {
    param([string] $Feature, [string] $State)
    Set-Feature -Name $Feature -On ($State -eq 'on')
    return @{ feature = $Feature; state = $State; restartNeeded = $true }
}

function RestoreFeature {
    param([hashtable] $Captured)
    Set-Feature -Name $Captured.name -On ([bool] $Captured.enabled)
}
