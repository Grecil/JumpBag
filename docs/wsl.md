# WSL and virtualization

This page covers WSL that won't install or start, and virtual machine apps that clash with Hyper-V. [Developer setup](dev.md) covers CUDA, PATH, Dev Drives and package managers.

The tool is `get_wsl_status`, or `jumpbag wsl` in a terminal. The actions are in the **wsl** pack, and the agent's instructions are in the **wsl** playbook.

## get_wsl_status

It reads the registry, WMI, file attributes and the DISM API. It never runs `wsl.exe`, so it doesn't start WSL.

| Section | What it shows |
| --- | --- |
| `virtualization` | Whether virtualization is on in the firmware, and whether Windows' hypervisor runs. While the hypervisor runs, the CPU hides the firmware setting, so the tool reports it as on. `hypervisorlaunchtype` (needs administrator rights). The five Windows features that WSL and VM apps need. Memory Integrity and Credential Guard, which also keep the hypervisor on. Exploit protection settings for `vmcompute.exe`, and a waiting restart |
| `wsl` | Store WSL or the old built-in one, with its version and service. Each distro's WSL version, state, location and disk size, which one is the default, and a disk that's missing, sparse, compressed or encrypted. Whether the WSL VM runs, and its memory. Docker Desktop's data disk. `.wslconfig` settings, and mistakes that WSL ignores without telling you: unknown keys, the wrong section, bad values, duplicates, a `.wslconfig.txt` |
| `vmApps` | VirtualBox, VMware Workstation and Player, Docker Desktop, BlueStacks, LDPlayer, MEmu, NoxPlayer |
| `error` | With `error="<code or message>"`: what the error means, its causes and fixes. `onThisPc` has the facts on this PC that confirm or rule out each cause |
| `problems` | What is broken now, in plain words, with the fix |
| `findings` | What else can cause trouble, in plain words, with the fix |

```powershell
jumpbag wsl
jumpbag wsl --error "Wsl/Service/CreateInstance/MountVhd/ERROR_FILE_NOT_FOUND"
```

It knows these errors:

- `0x80370102`, `0x80370114`, `0x8007019e`, `0x80040154`, `0x800701bc`, `0x80070422`, `0x80070003`, `0x80040306`
- `0x8000ffff` (catastrophic failure)
- `MountVhd/ERROR_FILE_NOT_FOUND`, which newer WSL calls `MountDisk/HCS/ERROR_FILE_NOT_FOUND`
- `ERROR_SHARING_VIOLATION`
- "virtual disk system limitation" and "no installed distributions"

Most of the explanations come from Microsoft's WSL troubleshooting page. One cause of `0x80370114`, exploit protection on `vmcompute.exe`, comes from community reports. For that one, the tool shows whether this PC has such a setting, and doesn't assume it.

## The wsl pack

| Action | Tier | Undo |
| --- | --- | --- |
| `wsl.config.set key value` | Auto + undo | Restores the whole file, or deletes it if the change created it |
| `wsl.config.reset key` | Auto + undo | The same |
| `wsl.default.set name` | Auto + undo | Sets the old default again |
| `wsl.distro.move name location` | Confirm | Moves the distro back |
| `wsl.feature.set feature state` | Confirm, needs a restart | Sets the feature back, after a restart |
| `wsl.shutdown` | Confirm | None. Linux programs that were stopped don't resume |
| `wsl.update` | Confirm | None. WSL has no supported way back to an older version |
| `wsl.distro.forget name` | Confirm | None, but it runs only when the distro's disk is already gone |

What to expect:

- **`wsl.distro.move`** stops the distro first. WSL keeps the disk open for about a minute after that. So if no other distro is running, JumpBag shuts WSL down, which frees the disk at once. If another distro is running, the move waits up to 90 seconds and then asks you to shut WSL down.
- **`wsl.feature.set`** may tell you to restart first. Windows can't change a feature again while its last change waits for a restart.
- **`wsl.update`** needs WSL to be there already. If it isn't, run `wsl --install`.

### Limits

- **JumpBag never unregisters a distro that has a disk.** `wsl --unregister` deletes the distro's folder. So `wsl.distro.forget` refuses while `ext4.vhdx` exists, or while the folder holds anything else.
- **It never writes kernel paths, kernel command lines or debug switches** in `.wslconfig`. It only reports them.
- **It only reads WSL's registry key.** WSL caches its list of distros, so an edit there wouldn't take effect. Every change goes through `wsl.exe`.
- **The hypervisor is in the boot pack.** `boot.hypervisor.set state=off` helps VMware, VirtualBox or anti-cheat software that clashes with Hyper-V. It also stops WSL 2. `state=auto` turns the hypervisor on again. JumpBag tries the change once, on a copy of the boot entry. If Windows doesn't start with it, the old entry does.
- **You change firmware settings yourself**, such as virtualization in the BIOS or UEFI.

## For pack authors

Scripts can call `wsl.exe` directly. For the common operations, the engine's `Invoke-WslManagement` is safer. It checks distro names and folders, and passes arguments without a shell. It covers `--shutdown`, `--terminate`, `--set-default`, `--manage <distro> --move`, `--unregister`, `--update` and `--list --running --quiet`.

A `.wslconfig` change needs no script:

```yaml
set_wsl_config:
  key: $key       # a setting packs may write, such as memory or networkingMode
  value: $value   # omit to remove the setting
applies: wsl-restart
touches: [wsl]
```

The engine saves the whole file and changes one line. It keeps comments, order and line endings, and then checks the result. Undo writes the saved file back byte for byte.

These built-in steps are for WSL: the `wsl_distro_exists` precondition, the `wsl_config`, `wsl_distro` and `windows_feature` captures, and the `wsl_config_is` and `windows_feature_is` checks. `windows_feature` reads the DISM API, which needs administrator rights. WMI doesn't show a change that waits for a restart, but DISM does.

## Tests

Unit tests cover `.wslconfig` edits (line endings, duplicates, sections), the error table, the findings, and the argument checks in `Invoke-WslManagement`. They also run `wsl.config.set` and its undo on a scratch file. Other tests check that a missing disk is recognized under both error names and matched to the right distro, and that `wsl.distro.forget` removes only that entry.
