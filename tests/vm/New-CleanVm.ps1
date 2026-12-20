<#
.SYNOPSIS
    Makes a clean Windows 11 VM in Hyper-V for the clean-PC run: an unattended install, one local administrator,
    and a Hyper-V checkpoint named "clean" to go back to before each run.

.DESCRIPTION
    Generation 2 with Secure Boot and a virtual TPM (Windows 11 needs both), 4 processors, 2 to 4 GB of dynamic
    memory, a 64 GB dynamic disk and the Default Switch. The answer file (autounattend.xml beside this script) goes
    on a second DVD built with IMAPI2, so no ADK is needed. The account's password is random and saved in the VM's
    folder as credential.txt: this VM is for testing and holds nothing else.

    Needs administrator rights (an elevated prompt, or jumpbag exec in a session) and Hyper-V. The install takes
    15 to 40 minutes; the script waits until PowerShell Direct answers, then shuts the VM down, removes the DVDs and
    takes the checkpoint. It changes nothing on this PC beyond the new VM and its folder.

.EXAMPLE
    .\New-CleanVm.ps1 -Iso D:\VMs\iso\Win11_26300_x64_en-us.iso
#>
param(
    [Parameter(Mandatory)] [string] $Iso,
    [string] $Name = 'jumpbag-clean',
    # The VM needs about 25 GB: give a folder on another drive when the system drive is short of space.
    [string] $Path = $(if (Test-Path 'D:\VMs') { 'D:\VMs' } else { "$env:USERPROFILE\VMs" }),
    [string] $Edition = 'Windows 11 Pro',
    # Microsoft's generic install key for Pro: it picks the edition and installs it unactivated.
    [string] $ProductKey = 'VK7JG-NPHTM-C97JM-9MPGT-3V66T',
    [string] $User = 'tester',
    [int] $TimeoutMinutes = 60
)

$ErrorActionPreference = 'Stop'
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this elevated (or through jumpbag exec): Hyper-V needs administrator rights.' }
if (-not (Get-Module -ListAvailable Hyper-V)) { throw 'Hyper-V is not installed.' }
$Iso = (Resolve-Path -LiteralPath $Iso).Path
if (Get-VM -Name $Name -ErrorAction SilentlyContinue) { throw "A VM named '$Name' already exists. Remove it first (Remove-VM, then its folder)." }

$folder = Join-Path $Path $Name
New-Item -ItemType Directory -Force -Path $folder | Out-Null

# Letters and digits only, so the password needs no escaping in the answer file.
$alphabet = [char[]]'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789'
$bytes = New-Object byte[] 20
[Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
$password = -join ($bytes | ForEach-Object { $alphabet[$_ % $alphabet.Length] })
Set-Content -LiteralPath (Join-Path $folder 'credential.txt') -Value "user: $User", "password: $password" -Encoding ASCII

# The answer file on its own small ISO: Windows Setup reads autounattend.xml from the root of any DVD.
$stage = Join-Path $folder 'unattend'
New-Item -ItemType Directory -Force -Path $stage | Out-Null
$template = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'autounattend.xml') -Raw
$answer = $template.Replace('{{EDITION}}', $Edition).Replace('{{PRODUCTKEY}}', $ProductKey).Replace('{{USER}}', $User).Replace('{{PASSWORD}}', $password)
[IO.File]::WriteAllText((Join-Path $stage 'autounattend.xml'), $answer, (New-Object Text.UTF8Encoding $false))

if (-not ('CleanVm.IsoWriter' -as [type])) {
    Add-Type -TypeDefinition @'
namespace CleanVm {
    public static class IsoWriter {
        public static void Write(string path, object stream, int blockSize, int blocks) {
            var source = (System.Runtime.InteropServices.ComTypes.IStream)stream;
            var buffer = new byte[blockSize];
            using (var target = System.IO.File.Create(path)) {
                for (var i = 0; i < blocks; i++) { source.Read(buffer, blockSize, System.IntPtr.Zero); target.Write(buffer, 0, blockSize); }
            }
        }
    }
}
'@
}
$unattendIso = Join-Path $folder 'unattend.iso'
$image = New-Object -ComObject IMAPI2FS.MsftFileSystemImage
$image.FileSystemsToCreate = 3   # ISO 9660 and Joliet
$image.VolumeName = 'UNATTEND'
$image.Root.AddTree($stage, $false)
$result = $image.CreateResultImage()
[CleanVm.IsoWriter]::Write($unattendIso, $result.ImageStream, $result.BlockSize, $result.TotalBlocks)
Remove-Item -LiteralPath $stage -Recurse -Force

$vhd = Join-Path $folder "$Name.vhdx"
New-VM -Name $Name -Generation 2 -Path $Path -MemoryStartupBytes 2GB -NewVHDPath $vhd -NewVHDSizeBytes 64GB -SwitchName 'Default Switch' | Out-Null
Set-VMMemory -VMName $Name -DynamicMemoryEnabled $true -MinimumBytes 2GB -StartupBytes 2GB -MaximumBytes 4GB
Set-VMProcessor -VMName $Name -Count 4
# ShutDown rather than the default Save: Save reserves a file the size of the VM's memory next to it.
# Nothing: a VM left on must not come back with this PC and fill the drive with Windows updates.
Set-VM -Name $Name -AutomaticCheckpointsEnabled $false -AutomaticStopAction ShutDown -AutomaticStartAction Nothing
Set-VMFirmware -VMName $Name -EnableSecureBoot On -SecureBootTemplate MicrosoftWindows
Set-VMKeyProtector -VMName $Name -NewLocalKeyProtector
Enable-VMTPM -VMName $Name
Enable-VMIntegrationService -VMName $Name -Name 'Guest Service Interface'
$setupDvd = Add-VMDvdDrive -VMName $Name -Path $Iso -Passthru
Add-VMDvdDrive -VMName $Name -Path $unattendIso
Set-VMFirmware -VMName $Name -BootOrder $setupDvd, (Get-VMHardDiskDrive -VMName $Name)

Start-VM -Name $Name
# "Press any key to boot from CD or DVD" waits a few seconds; later restarts skip it and boot from the disk.
$vm = Get-CimInstance -Namespace root\virtualization\v2 -ClassName Msvm_ComputerSystem -Filter "ElementName='$Name'"
$keyboard = Get-CimAssociatedInstance -InputObject $vm -ResultClassName Msvm_Keyboard
$until = (Get-Date).AddSeconds(25)
while ((Get-Date) -lt $until) {
    Invoke-CimMethod -InputObject $keyboard -MethodName TypeKey -Arguments @{ keyCode = [uint32]13 } | Out-Null
    Start-Sleep -Milliseconds 500
}

Write-Host "Installing Windows in '$Name'; waiting up to $TimeoutMinutes minutes for PowerShell Direct..."
$credential = New-Object Management.Automation.PSCredential($User, (ConvertTo-SecureString $password -AsPlainText -Force))
$deadline = (Get-Date).AddMinutes($TimeoutMinutes)
$guest = $null
while (-not $guest -and (Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 30
    try {
        $guest = Invoke-Command -VMName $Name -Credential $credential -ErrorAction Stop -ScriptBlock {
            $policy = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy' -ErrorAction SilentlyContinue
            [pscustomobject]@{
                Build = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').DisplayVersion + ' ' + [Environment]::OSVersion.Version
                Edition = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').EditionID
                SmartAppControl = $policy.VerifiedAndReputablePolicyState   # 0 off, 1 on, 2 evaluation
            }
        }
    }
    catch { }
}
if (-not $guest) { throw "Windows didn't answer within $TimeoutMinutes minutes. Open the VM in Hyper-V Manager to see where setup stopped." }

Stop-VM -Name $Name
Get-VMDvdDrive -VMName $Name | Remove-VMDvdDrive
Remove-Item -LiteralPath $unattendIso -Force
Set-VMFirmware -VMName $Name -FirstBootDevice (Get-VMHardDiskDrive -VMName $Name)
Checkpoint-VM -Name $Name -SnapshotName 'clean'

Write-Host "Ready: '$Name', Windows $($guest.Build) $($guest.Edition), Smart App Control state $($guest.SmartAppControl) (0 off, 1 on, 2 evaluation)."
Write-Host "Checkpoint 'clean' taken; the VM is off. Credentials: $(Join-Path $folder 'credential.txt')"
