<!-- Use for: Test files, installers and tweaks in Windows Sandbox, a disposable copy of Windows that is wiped when closed - turning it on, writing .wsb configuration files (read-only shared folders, no network, startup commands), and its limits. Use when the user wants to try a suspicious file or unknown installer safely, test a script or registry tweak before running it for real, or asks about Windows Sandbox. -->

# Windows Sandbox

## Rules

- Requirements: Windows Pro, Enterprise or Education, with virtualization enabled in the BIOS. On Home, use a virtual machine instead (Hyper-V isn't on Home either; VirtualBox or VMware are alternatives).
- **Turning it on** is a Windows feature change that needs a reboot: Confirm tier.
  `Enable-WindowsOptionalFeature -Online -FeatureName Containers-DisposableClientVM -All` (admin). Undo with `Disable-WindowsOptionalFeature`.
- **Share folders read-only** unless the user needs to bring files back. A writable shared folder lets anything inside the sandbox change or encrypt the real files.
- **Turn networking off** for suspicious files, so they can't download more or reach your network.
- The sandbox is a strong safety layer, not a guarantee. For known malware, don't run it at all: scan it with Microsoft Defender.

## Check availability

```powershell
Get-WindowsOptionalFeature -Online -FeatureName Containers-DisposableClientVM   # State: Enabled or Disabled (admin)
(Get-CimInstance Win32_ComputerSystem).HypervisorPresent                        # True if a hypervisor already runs
(Get-CimInstance Win32_Processor).VirtualizationFirmwareEnabled                 # True if it's on in the firmware; False means nothing while a hypervisor runs
```

## Configuration files (.wsb)

A `.wsb` file is XML; double-clicking it starts the sandbox with those settings. Writing one is harmless; starting it is what runs code.

```xml
<Configuration>
  <Networking>Disable</Networking>
  <vGPU>Disable</vGPU>
  <ClipboardRedirection>Disable</ClipboardRedirection>
  <MappedFolders>
    <MappedFolder>
      <HostFolder>C:\Users\you\Downloads\to-test</HostFolder>
      <SandboxFolder>C:\Users\WDAGUtilityAccount\Desktop\to-test</SandboxFolder>
      <ReadOnly>true</ReadOnly>
    </MappedFolder>
  </MappedFolders>
  <LogonCommand>
    <Command>explorer.exe C:\Users\WDAGUtilityAccount\Desktop\to-test</Command>
  </LogonCommand>
</Configuration>
```

| Setting | Values | Use |
| --- | --- | --- |
| `Networking` | `Default`, `Disable` | Disable for anything suspicious |
| `vGPU` | `Default`, `Disable` | Disable to reduce the attack surface; enable for graphics-heavy tests |
| `MappedFolders` | host folder, sandbox folder, `ReadOnly` | Bring files in; keep `true` unless results must come back |
| `ClipboardRedirection` | `Default`, `Disable` | Disable for untrusted tests |
| `LogonCommand` | a command | Run something at startup, for example open the folder or run an install script |
| `MemoryInMB` | a number | Give more RAM for heavy apps |
| `ProtectedClient`, `AudioInput`, `VideoInput`, `PrinterRedirection` | `Enable` or `Disable` | Tighten further for untrusted files |

## Uses in this project

- **Try a downloaded installer** before installing it for real: read-only folder, no network unless the installer needs it.
- **Test a registry tweak or a script** before applying it with the registry pack: run it in the sandbox, check the effect, then apply it for real (with undo).
- **Open a suspicious document** with networking off.

## Limits

- Everything inside is deleted when the sandbox closes, including anything saved there. Copy results out through a writable mapped folder if needed.
- Only one sandbox runs at a time. It starts as a clean, current copy of the host's Windows, without the host's apps.
- Some software detects virtual machines and behaves differently, so a clean result isn't proof a file is safe.
