# Developer setup

JumpBag sorts out the things that make a Windows dev machine confusing: which copy of a tool runs, PATH clutter, Store placeholders, and CUDA. It has a read-only tool, `get_dev_environment` (`jumpbag dev`); the **dev** pack; an engine cmdlet, `Edit-PathVariable`; and the **dev** playbook.

## get_dev_environment

| Section | What it shows |
| --- | --- |
| `path` | Every machine and user PATH entry in search order, whether the folder exists, and which earlier entry it repeats (compared with variables expanded, case and trailing `\` ignored) |
| `tools` | For python, python3, py, pip, uv, conda, node, npm, pnpm, yarn, java, javac, dotnet, git, go, rustc, cargo, gcc, clang, cmake, make, nvcc, docker, code and gh: the copy that runs, its version, which package manager installed it, the copies it hides, and whether it's the Store's placeholder |
| `packageManagers` | winget, scoop, chocolatey |
| `gpu` | NVIDIA GPU, driver, newest CUDA the driver supports, installed CUDA toolkits, `CUDA_PATH`, and whether the driver provides CUDA to WSL (`System32\lxss\lib\libcuda.so`) |
| `longPathsEnabled`, `developerMode`, `devDrivesEnabled`, `devDrives` | As named |

Nothing is run except `nvidia-smi` and `fsutil devdrv query`. Tools are found by walking PATH, not by running them; versions come from the files' version information.

Typical findings: Windows folders repeated in the system PATH under different casing (`C:\Windows\system32` and `C:\WINDOWS\system32`), `python3` opening the Store's placeholder, one Python hiding another, and a GPU driver that already provides CUDA to WSL with no toolkit installed (PyTorch doesn't need one).

## The dev pack

| Action | Tier | Notes |
| --- | --- | --- |
| `dev.path.dedupe` | Auto + undo | User PATH: repeats, and entries the machine PATH already has |
| `dev.path.dedupe-machine` | Confirm + undo, admin | System PATH repeats |
| `dev.path.remove entry` | Auto + undo | User PATH |
| `dev.path.remove-machine entry` | Confirm + undo, admin | Windows' own folders refused, except a repeat |
| `dev.path.add entry position` | Auto + undo | Adds, or moves an existing entry to the start or end |
| `dev.long-paths.enable` | Auto + undo, admin | `LongPathsEnabled` |
| `dev.developer-mode.enable` | Confirm + undo, admin | Symlinks without admin; also sideloading |

PATH edits go through `Edit-PathVariable`, an engine cmdlet, rather than registry cmdlets. PowerShell's registry cmdlets expand `%SystemRoot%` and other variables when reading, so writing the value back would bake them in. The cmdlet:

- reads and writes the raw value and keeps its type (`REG_EXPAND_SZ`);
- refuses to remove Windows' own folders, except a repeat;
- refuses to add a folder that doesn't exist or that contains `;`;
- tells running programs the environment changed.

The engine captures the exact previous value with `registry_value`, and undo writes it back and confirms the match. Installing tools, CUDA toolkits and Dev Drives stay with the user. The skill gives the steps.

## CUDA for PyTorch in WSL

With an NVIDIA driver that provides CUDA to WSL, no Linux driver or CUDA toolkit is needed inside the distro: `nvidia-smi` sees the GPU through the Windows driver (`/usr/lib/wsl/lib/libcuda.so`), and `pip install torch --index-url https://download.pytorch.org/whl/cu128` in a venv is enough.

Expect the distro's disk to grow by about 10 GB, almost all of it PyTorch's CUDA libraries. On a small C: drive, install the distro elsewhere (`wsl --install --location`), or move it afterwards with `wsl.distro.move`.
