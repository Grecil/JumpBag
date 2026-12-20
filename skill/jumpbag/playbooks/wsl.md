<!-- Use for: Fix and tune WSL (Windows Subsystem for Linux) and virtualization on Windows - WSL install and startup errors (0x80370102, 0x80370114, 0x8007019e, 0x800701bc, catastrophic failure, MountVhd or MountDisk ERROR_FILE_NOT_FOUND), virtualization off in the BIOS, .wslconfig memory, CPU, swap and networking settings, distros filling the C: drive, Docker Desktop's WSL disks, and VirtualBox or VMware running slowly or refusing to start beside Hyper-V. Use when WSL, a Linux distro, Docker Desktop, Hyper-V, VirtualBox, VMware, vmmem, .wslconfig or an Android emulator comes up. -->

# WSL and virtualization

## Rules

- **Look first:** `get_wsl_status`. It's read-only and doesn't start WSL. If the user has an error message, pass it as `error` (`get_wsl_status error="0x80370114"`): the result explains it and lists what this PC shows about each cause.
- **Changes go through the wsl pack**, never through `wsl.exe` commands you run yourself:
  - `wsl.config.set key=<setting> value=<value>` and `wsl.config.reset key=<setting>`: Auto + undo. They change one line of `%UserProfile%\.wslconfig` and keep the rest; undo puts the file back exactly. Values WSL would ignore are refused up front. WSL reads the file when it next starts.
  - `wsl.shutdown`: Confirm, irreversible. Stops every distro and Docker's containers. Needed for `.wslconfig` changes to apply now.
  - `wsl.default.set name=<distro>`: Auto + undo.
  - `wsl.distro.move name=<distro> location=<empty folder>`: Confirm + undo. Moves the distro's disk (for example to D:). Not for Docker's distros.
  - `wsl.distro.forget name=<distro>`: Confirm, irreversible. Only for a distro whose disk is **already gone**. It refuses while the disk exists, because unregistering deletes it.
  - `wsl.update`: Confirm, irreversible (no supported downgrade). Updates a WSL that's there; a PC with none needs `wsl --install --no-distribution` (exec), and it refuses.
  - `wsl.feature.set feature=<name> state=on|off`: Confirm + undo, restart needed. Features: `VirtualMachinePlatform`, `Microsoft-Windows-Subsystem-Linux`, `HypervisorPlatform`, `Microsoft-Hyper-V-All`, `Containers-DisposableClientVM` (Sandbox).
- **Never unregister a distro that still has its disk**, never run `wsl --unregister` for the user, and never suggest it as a fix for a startup error. It deletes everything in the distro. If someone really wants a distro gone, have them back it up first (`wsl --export <distro> <file>.tar`) and run it themselves.
- **The agent can't change firmware.** Turning on virtualization in the BIOS or UEFI settings is a step for the user; give it exactly. The hypervisor itself is the agent's: `boot.hypervisor.set state=auto` turns it back on (tried once first: the old boot entry stays the default until Windows starts with the change), and `state=off` turns it off for VMware, VirtualBox or anti-cheat, which also stops WSL 2.
- Keep a dead-simple fallback in mind: most one-off WSL glitches clear with `wsl.shutdown`, and then a PC restart.

## Install and startup errors

| Error | Usual cause | Fix |
| --- | --- | --- |
| `0x80370102` "virtual machine could not be started because a required feature is not installed" | Virtualization off in firmware, or Virtual Machine Platform off, or `hypervisorlaunchtype Off` | Firmware: Intel VT-x / AMD SVM, usually under Advanced or CPU settings. Then `wsl.feature.set feature=VirtualMachinePlatform state=on`; for `hypervisorlaunchtype Off`, `boot.hypervisor.set state=auto`. Restart |
| `0x80370114` "operation could not be started because a required feature is not installed" | Exploit protection overrides on `vmcompute.exe` (often Control Flow Guard), or Hyper-V features half-installed | If `get_wsl_status` shows `vmComputeExploitProtection`: Windows Security, App & browser control, Exploit protection settings, Program settings, `vmcompute.exe`, remove it (or untick Override for CFG), restart. Otherwise turn Virtual Machine Platform on |
| `0x8007019e`, or `0x80040154` after an update | The WSL feature is off | `wsl --install --no-distribution`, or `wsl.feature.set feature=Microsoft-Windows-Subsystem-Linux state=on`, restart |
| `0x800701bc`, "requires an update to its kernel component" | Old WSL without its kernel | `wsl.update` |
| `0x80070422` | WSL service disabled | `services.start-type.set name=WSLService start_type=Automatic` |
| `0x8000ffff`, "catastrophic failure" | WSL in a bad state | `wsl.shutdown`, then `wsl.update`, then restart; if it persists, repair playbook (DISM, then SFC) |
| `MountVhd/ERROR_FILE_NOT_FOUND`, or `MountDisk/HCS/ERROR_FILE_NOT_FOUND` on newer WSL | The distro's `ext4.vhdx` was deleted or moved | Moved: put it back, or `wsl --import-in-place <name> <vhdx>`. Gone: `wsl.distro.forget`. Docker's distros: restart or reset Docker Desktop |
| `ERROR_SHARING_VIOLATION`, "vhdx is in use" | The disk is attached elsewhere or held by backup/sync software | `wsl.shutdown`, detach it, keep distros out of OneDrive |
| "virtual disk system limitation" | The distro folder is compressed or encrypted | Untick Compress and Encrypt in the folder's Properties, Advanced |
| "has no installed distributions" | Nothing installed yet | `wsl --install -d Ubuntu` (the user runs it; it downloads) |

`get_wsl_status` also notices a hypervisor that should run but doesn't. As administrator, it reads `hypervisorlaunchtype` from the boot configuration.

## .wslconfig

The file doesn't exist until someone creates it (`wsl.config.set` creates it). It lives in the user folder, named exactly `.wslconfig`. Notepad's `.wslconfig.txt` is ignored, and the tool flags it. Settings people change:

| Need | Setting |
| --- | --- |
| vmmem uses too much RAM | `memory=8GB` (default: half the PC's memory); `autoMemoryReclaim=gradual` returns cached memory to Windows |
| Limit CPU | `processors=4` |
| No swap file | `swap=0` |
| VPN or localhost trouble, reach WSL from the LAN | `networkingMode=mirrored` (Windows 11 22H2+); `dnsTunneling=true` for DNS behind VPNs |
| Stop WSL shutting down when idle | `vmIdleTimeout` (ms) |

`get_wsl_status` lists the problems WSL would silently ignore: unknown keys, keys in the wrong section, bad values and duplicates. Offer to fix them with `wsl.config.set` or `wsl.config.reset`. Changes apply after `wsl.shutdown`, or about 8 seconds after every distro closes.

## Disk space

WSL disks grow and never shrink by themselves. The tool reports each distro's disk size and Docker's data disk. When C: is short:

- Move a big distro to another drive: `wsl.distro.move` (undo moves it back).
- Docker: move its data in Docker Desktop (Settings, Resources, Advanced, Disk image location). `docker system df` shows what fills it. Pruning deletes images and volumes, so it's the user's call.
- Clean inside the distro (caches, old builds) first. A sparse disk gives freed space back to Windows on its own, but Microsoft disables it by default because it can corrupt data (especially if the Windows drive runs out of space). Recent WSL requires `wsl --manage <distro> --set-sparse true --allow-unsafe`, and the pack doesn't switch it. Only if the user accepts that risk and backs up first (`wsl --export`), have them run it themselves.

## Putting WSL and Docker on another drive

The target must be a **fixed NTFS drive** with room for the whole disk plus some spare. FAT32 and exFAT can't hold files over 4 GB, removable drives come and go, and synced folders (OneDrive) lock the disk. Never compress or encrypt the folder.

| Goal | How |
| --- | --- |
| Every new distro on D: | `wsl.config.set key=distributionInstallPath value=D:\WSL` (Auto + undo; written as `D:\\WSL`, as Microsoft's docs ask). Applies to distros installed afterwards |
| One new distro on D: | `wsl --install -d Ubuntu-24.04 --location D:\WSL\Ubuntu` (the user runs it; it downloads) |
| An existing distro | `wsl.distro.move name=<distro> location=D:\WSL\<distro>` (Confirm + undo). Its users, files and default user stay as they were |
| Docker Desktop's data | Docker Desktop, Settings, Resources, Advanced, **Disk image location**, Browse to an empty folder such as `D:\Docker`, then Apply & restart. Docker moves its disk itself and can take several minutes. Afterwards `get_wsl_status` shows `wsl.dockerDataDisk` in the new place |

Why the usual methods fail:

- **Outdated Docker guides** export and re-import `docker-desktop-data`. Current Docker Desktop has no such distro; its data is `docker_data.vhdx`. Following them leaves Docker on C: or gives it a new empty disk. Use the Disk image location setting.
- **Moving `ext4.vhdx` by hand**: WSL still looks in the old place, giving `MountDisk`/`MountVhd` `ERROR_FILE_NOT_FOUND`. Move it back, or use `wsl.distro.move`.
- **`wsl --export` / `--import`** works, but the imported distro logs in as root until the default user is set again (`wsl --manage <distro> --set-default-user <name>`). `wsl.distro.move` avoids the round trip and keeps the user.
- **Not enough room during a move**: the copy needs the full disk size free on the target first.

The old copy's space on C: comes back once the move finishes. If `get_disk_usage` still shows the old file, the move didn't complete. Check `get_wsl_status` for where WSL and Docker point now.

## VirtualBox, VMware and Android emulators beside Hyper-V

While anything uses Windows' hypervisor (Virtual Machine Platform for WSL 2 and Docker, Hyper-V, Sandbox, Memory Integrity, Credential Guard), other VM apps either run on top of it or not at all:

- VirtualBox 6+ and VMware 15.5.5+ run on top of it, more slowly. VirtualBox shows a green turtle. They need `wsl.feature.set feature=HypervisorPlatform state=on`.
- Older VirtualBox or VMware won't start: update them.
- Full speed means turning **all** of those users off (each with `wsl.feature.set ... state=off`). WSL 2, Docker and Sandbox then stop working. Lay out that trade-off and let the user choose. Don't do it unasked. Memory Integrity also keeps the hypervisor on, but don't offer to turn it off for speed: that weakens security for performance.

## When the agent can't help directly

- Firmware virtualization: a user step (above). The hypervisor launch setting: `boot.hypervisor.set`.
- Installing a distro, `wsl --export` / `--import` / `--unregister`: the user runs them; explain each first.
- Problems inside Linux (apt, systemd, permissions): that's Linux administration, not this pack. Help with the commands, but they run in the distro, not through the agent's tools.
- Running Linux commands from Windows: Windows PowerShell mangles nested quotes in `wsl -- bash -c "..."`. For anything with quotes, write a script (LF line endings) and run `wsl -d <distro> -- bash /mnt/c/path/to/script.sh`.
