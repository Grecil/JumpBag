# WSL and virtualization (phase 6)

Phase 6 starts with the biggest gap in the demand data ([demand.md](demand.md)): WSL that won't install or start, and virtual machine apps that clash with Hyper-V. It has four parts:

- a read-only tool, `get_wsl_status`, and the `jumpbag wsl` command;
- the **wsl** pack, whose changes can be undone where Windows allows it;
- an engine addition, `set_wsl_config`, which edits `.wslconfig` and restores the exact file on undo;
- the **wsl** playbook.

Developer setup (CUDA, PATH and runtimes, Dev Drive, package managers) is the second half of phase 6.

## get_wsl_status

It answers without starting WSL. It reads the registry, WMI, file attributes and the DISM API, and never runs `wsl.exe`.

| Section | What it shows |
| --- | --- |
| `virtualization` | Firmware virtualization (reported as on while Windows' hypervisor runs, because the CPU hides the flag then); whether the hypervisor runs; `hypervisorlaunchtype` (as administrator, from `bcdedit /enum`, read-only); the five features WSL and VM apps depend on; Memory Integrity and Credential Guard, which also keep the hypervisor on; exploit protection overrides on `vmcompute.exe`; a pending restart |
| `wsl` | Store WSL or the old inbox one, its version and service; each distro's WSL version, default, state, location, disk size on the drive, and a missing, sparse, compressed or encrypted disk; `.wslconfig` settings and mistakes WSL ignores silently (unknown keys, wrong section, bad values, duplicates, a `.wslconfig.txt`); whether the WSL VM runs and its memory; Docker Desktop's data disk |
| `vmApps` | VirtualBox, VMware Workstation/Player, Docker Desktop, BlueStacks, LDPlayer, MEmu, NoxPlayer |
| `error` | With `error="<code or message>"`: the known meaning, causes and fixes, plus `onThisPc`, the facts on this PC that confirm or rule out each cause |
| `findings` | Plain-language problems with the action that fixes each one |

Known errors: `0x80370102`, `0x80370114`, `0x8007019e`, `0x80040154`, `0x800701bc`, `0x80070422`, `0x8000ffff` (catastrophic failure), `MountVhd/ERROR_FILE_NOT_FOUND` (and `MountDisk/HCS/ERROR_FILE_NOT_FOUND` on newer WSL), `ERROR_SHARING_VIOLATION`, "virtual disk system limitation", `0x80070003`, `0x80040306`, and "no installed distributions". Most come from Microsoft's WSL troubleshooting page. The `vmcompute.exe` exploit-protection cause of `0x80370114` comes from community reports, so the tool shows whether this PC has such an override rather than assuming it.

```powershell
jumpbag wsl
jumpbag wsl --error "Wsl/Service/CreateInstance/MountVhd/ERROR_FILE_NOT_FOUND"
```

## The wsl pack

| Action | Tier | Undo |
| --- | --- | --- |
| `wsl.config.set key value` | Auto + undo | Restores the whole file (or deletes it if the change created it) |
| `wsl.config.reset key` | Auto + undo | Same |
| `wsl.default.set name` | Auto + undo | Sets the previous default again |
| `wsl.distro.move name location` | Confirm | Moves the distro back |
| `wsl.feature.set feature state` | Confirm, restart | Sets the feature back (after a restart) |
| `wsl.shutdown` | Confirm | Irreversible: stopped Linux programs don't resume |
| `wsl.update` | Confirm | Irreversible: no supported downgrade |
| `wsl.distro.forget name` | Confirm | Irreversible, but only allowed when the distro's disk is already gone |

Safety choices:

- **Packs can't run `wsl.exe`.** It can run any Linux command, so the validator refuses it in a manifest's `commands`, as it does shells. Scripts use the engine's `Invoke-WslManagement` cmdlet instead. It runs only `--shutdown`, `--terminate`, `--set-default`, `--manage <distro> --move`, `--unregister` and `--update`, with distro names and folders checked and arguments passed without a shell.
- **A distro with a disk is never unregistered.** `wsl.distro.forget` refuses while `ext4.vhdx` exists, and while the distro's folder holds anything else, because `wsl --unregister` deletes that folder.
- **Kernel paths, kernel command lines and debug switches in `.wslconfig` are never written**, only reported.
- **No firmware or boot changes.** Virtualization in the firmware and `hypervisorlaunchtype` are user steps; `bcdedit` stays on the Never list (`/enum` is allowed for reading).
- **WSL's registry key is only read.** WSL's service caches its distro list, so edits to the registry wouldn't take effect anyway; every change goes through `wsl.exe`.

`.wslconfig` changes are declarative:

```yaml
set_wsl_config:
  key: $key       # a setting packs may write, such as memory or networkingMode
  value: $value   # omit to remove the setting
applies: wsl-restart
touches: [wsl]
```

The engine saves the whole file, changes one line (keeping comments, order and line endings), checks it, and on undo writes the saved file back byte for byte.

New built-in steps: the `wsl_distro_exists` precondition; the `wsl_config`, `wsl_distro` and `windows_feature` captures; the `wsl_config_is` and `windows_feature_is` checks. `windows_feature` reads the DISM API (administrator), which, unlike WMI, shows changes waiting for a restart.

## Tested

- 403 unit tests pass, including `.wslconfig` editing (line endings, duplicates, sections), the error table, the findings, the argument guard in `Invoke-WslManagement`, and a real `wsl.config.set` run and undo against a scratch file.
- Live on this PC (read-only): WSL 2.7.11, Docker Desktop's distro as the default, its 11.8 GB data disk, Memory Integrity keeping the hypervisor on, and `hypervisorlaunchtype Auto`, all reported correctly.
- Live on this PC, `wsl.config.set memory=8GB` and its undo: the file came back byte for byte.
- Planted fault, live on 2026-11-24 (WSL 2.7.11): a throwaway distro was imported, and while its disk was there, `wsl.distro.forget` refused at its precondition and changed nothing. WSL was stopped and the disk deleted. Starting the distro then failed with `Wsl/Service/CreateInstance/MountDisk/HCS/ERROR_FILE_NOT_FOUND`; newer WSL says MountDisk where older WSL said MountVhd, and the error table now matches both. `get_wsl_status` flagged the missing disk and matched the error to the one distro it affected. `wsl.distro.forget` removed the entry and its empty folder, and Docker Desktop's distro and both of its disks were untouched.
- Not yet live: the feature toggle and a distro move.
- Docker Desktop's data disk moved to D: on 2026-11-24 through its Disk image location setting. `get_wsl_status` followed it: `docker_data.vhdx` (11.8 GB) is now at `D:\VMs\DockerDesktopWSL\disk`, with Docker's distro beside it, and the old copy on C: is gone. C: went from 20.6 to 31.5 GB free, and the engine still lists its 2 images.
