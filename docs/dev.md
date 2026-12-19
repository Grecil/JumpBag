# Developer setup

On a Windows dev machine, it's often unclear which copy of a tool runs. PATH fills up, the Store adds placeholders, and CUDA has its own rules. JumpBag shows you what's there and fixes the PATH.

The tool is `get_dev_environment`, or `jumpbag dev` in a terminal. The actions are in the **dev** pack. The agent's instructions are in the **dev** playbook.

## get_dev_environment

| Section | What it shows |
| --- | --- |
| `path` | Every PATH entry, machine and user, in search order. Whether the folder exists, and which earlier entry it repeats. It expands variables and ignores case and a trailing `\` before it compares |
| `tools` | For each tool, the copy that runs, its version, which package manager installed it, the copies it hides, and whether it's the Store's placeholder |
| `packageManagers` | winget, scoop, chocolatey |
| `gpu` | The NVIDIA GPU and driver, the newest CUDA that the driver supports, installed CUDA toolkits, `CUDA_PATH`, and whether the driver provides CUDA to WSL (`System32\lxss\lib\libcuda.so`) |
| `longPathsEnabled`, `developerMode`, `devDrivesEnabled`, `devDrives` | What the name says |

It looks for these tools:

- **Python:** python, python3, py, pip, uv, conda
- **JavaScript:** node, npm, pnpm, yarn
- **Other languages:** java, javac, dotnet, go, rustc, cargo, gcc, clang, cmake, make, nvcc
- **Other tools:** git, gh, docker, code

It finds them by walking PATH and reads each version from the file. The only programs it runs are `nvidia-smi` and `fsutil devdrv query`.

It often finds:

- Windows folders listed twice in the system PATH, in different case (`C:\Windows\system32` and `C:\WINDOWS\system32`)
- `python3` opening the Store's placeholder
- one Python hiding another
- a GPU driver that already provides CUDA to WSL, with no toolkit installed. PyTorch doesn't need one

## The dev pack

| Action | Tier | Notes |
| --- | --- | --- |
| `dev.path.dedupe` | Auto + undo | Removes repeats from the user PATH, and entries that the machine PATH already has |
| `dev.path.dedupe-machine` | Confirm + undo, admin | Removes repeats from the system PATH |
| `dev.path.remove entry` | Auto + undo | User PATH |
| `dev.path.remove-machine entry` | Confirm + undo, admin | Won't remove Windows' own folders, except a repeat |
| `dev.path.add entry position` | Auto + undo | Adds an entry, or moves one to the start or the end |
| `dev.long-paths.enable` | Auto + undo, admin | Sets `LongPathsEnabled` |
| `dev.developer-mode.enable` | Confirm + undo, admin | Allows symlinks without admin rights. It also allows sideloading |

JumpBag doesn't install tools, CUDA toolkits or Dev Drives. The skill gives you the steps.

### Why PATH edits use their own cmdlet

PowerShell's registry cmdlets expand `%SystemRoot%` and other variables when they read PATH. If you wrote that value back, the variables would be gone. So the engine has `Edit-PathVariable`, which:

- reads and writes the raw value, and keeps its type (`REG_EXPAND_SZ`)
- won't remove Windows' own folders, except a repeat
- won't add a folder that doesn't exist, or one with `;` in its name
- tells running programs that the environment changed

The engine saves the exact old value with `registry_value`. Undo writes it back and checks that it matches.

## CUDA for PyTorch in WSL

If your NVIDIA driver provides CUDA to WSL, you need no Linux driver and no CUDA toolkit in the distro. `nvidia-smi` sees the GPU through the Windows driver (`/usr/lib/wsl/lib/libcuda.so`). In a venv, this is enough:

```bash
pip install torch --index-url https://download.pytorch.org/whl/cu128
```

The distro's disk grows by about 10 GB, and almost all of that is PyTorch's CUDA libraries. If C: is small, install the distro on another drive (`wsl --install --location`), or move it later with `wsl.distro.move`.
