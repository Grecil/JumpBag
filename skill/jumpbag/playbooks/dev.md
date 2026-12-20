<!-- Use for: Set up and untangle a Windows developer machine - PATH problems (the wrong python, node or java runs, "python" opens the Microsoft Store, repeated or dead PATH entries), several copies of a runtime, winget/scoop/chocolatey, CUDA for PyTorch or TensorFlow on Windows and in WSL (driver vs toolkit versions, torch.cuda.is_available() is False), long path errors, symlinks and Developer Mode, and Dev Drive. Use when the user sets up a dev environment, asks which version of a tool runs, hits "is not recognized as an internal or external command", or wants GPU acceleration for machine learning. -->

# Developer setup

## Rules

- **Look first:** `get_dev_environment`. It's read-only. It shows every PATH entry, which copy of each tool runs and which copies it hides, Store placeholders, the GPU and CUDA, long paths, Developer Mode and Dev Drives.
- **PATH changes go through the dev pack**, never `setx` (it truncates PATH at 1024 characters) and never by pasting a new value. Each saves the exact old value, so `jumpbag undo` puts it back:
  - `dev.path.dedupe` (your PATH) and `dev.path.dedupe-machine` (system, Confirm): remove repeats and keep the first of each. What runs doesn't change.
  - `dev.path.remove entry="<folder>"` and `dev.path.remove-machine` (Confirm). Windows' own folders are refused, except a repeat of one.
  - `dev.path.add entry="<folder>" position=start|end`: add a folder or move it first, to pick which copy of a tool runs.
- `dev.long-paths.enable` (Auto + undo, admin) and `dev.developer-mode.enable` (Confirm + undo, admin).
- New terminals see PATH changes; terminals and editors already open keep the old PATH until restarted.
- **Installing software is the user's call.** Give exact `winget install --id <Id> -e` commands (apps playbook), and run them only after a yes.

## Which copy runs

Windows searches the machine PATH first, then the user PATH. The first match wins.

| Symptom | Cause | Fix |
| --- | --- | --- |
| `python` or `python3` opens the Microsoft Store | The Store's placeholder in WindowsApps comes first, or it's the only `python3` (python.org installs no `python3.exe`) | Settings, Apps, Advanced app settings, App execution aliases: turn off "App Installer python.exe" and "python3.exe". Use `py` (the Python launcher) or `python` |
| An old Python, Node or Java runs | Another copy sits earlier on PATH (the tool lists what it hides) | `dev.path.add entry="<folder of the one you want>" position=start` changes the user PATH only, so it won't beat a copy in the machine PATH (which comes first). Remove the old copy's folder instead (`dev.path.remove-machine` for the machine PATH). A version manager (pyenv-win, nvm, fnm) is better for several versions |
| "is not recognized as an internal or external command" | Its folder isn't on PATH, or the terminal was opened before the install | Open a new terminal; else `dev.path.add` with the folder that holds the .exe |
| PATH repeats or lists dead folders | Installers add and never remove | `dev.path.dedupe`, `dev.path.remove`. The tool skips folders that installers create later (`.dotnet\tools`, `go\bin`, `.cargo\bin`) |

`get_dev_environment` reports which package manager installed each tool (winget, scoop, chocolatey, the Store, conda). Two managers installing the same tool is the usual cause of two copies. Pick one manager per tool.

## CUDA and machine learning

- **The NVIDIA driver is the only thing Windows needs for PyTorch.** PyTorch's pip wheels bring their own CUDA runtime. A CUDA toolkit (`nvcc`) is only for compiling CUDA code. `gpu.cudaSupported` is the newest CUDA the driver handles. Pick a PyTorch build with that version or lower (pytorch.org's selector gives the exact `pip install` line, with `--index-url https://download.pytorch.org/whl/cu<version>`).
- `torch.cuda.is_available()` is False: usually the CPU-only wheel was installed (plain `pip install torch` on Windows). Reinstall from the CUDA index URL. Otherwise the driver is too old for that build. Check with `python -c "import torch; print(torch.__version__, torch.version.cuda)"`.
- A toolkit newer than the driver supports: programs fail with "driver version is insufficient". Update the driver (NVIDIA's site or the NVIDIA app), not the toolkit.
- **In WSL**, the Windows driver provides CUDA to Linux (`gpu.wslCudaLibrary` true). **Never install an NVIDIA Linux driver inside WSL**, which breaks it. In the distro: `pip install torch --index-url https://download.pytorch.org/whl/cu<version>`, then `python3 -c "import torch; print(torch.cuda.is_available())"`. `nvidia-smi` inside WSL should list the GPU. If not, update the Windows driver and `wsl.shutdown` (wsl playbook).
- Laptops with two GPUs: Settings, System, Display, Graphics can pin python.exe to the NVIDIA GPU, but CUDA uses the NVIDIA GPU regardless.

## Long paths, symlinks, Dev Drive

- "Filename too long" or path errors deep in `node_modules` or `site-packages`: `dev.long-paths.enable`, then `git config --system core.longpaths true` for Git (the user runs it).
- Symlinks fail without admin (`npm`, `pnpm`, `git` with `core.symlinks`): `dev.developer-mode.enable`. It also allows installing apps from outside the Store, which is why it's Confirm tier.
- **Dev Drive** (Windows 11): a ReFS volume tuned for source code and package caches, with Defender scanning them asynchronously. Create one in Settings, System, Storage, Advanced storage settings, Disks & volumes, Create Dev Drive. A VHD (virtual disk file) is the safe choice: it doesn't repartition anything. The agent doesn't format or partition disks (disks playbook). Then move caches with environment variables such as `npm_config_cache`, `PIP_CACHE_DIR` and `NUGET_PACKAGES`.

## "Port already in use" that nothing uses (error 10013)

`diagnose_network` → `reservedPorts` lists the TCP ranges Windows keeps for itself; Hyper-V, WSL 2 and Docker reserve blocks at random, and a dev server can't listen inside one ("An attempt was made to access a socket in a way forbidden by its access permissions"). It flags common dev ports caught in a range, and a dynamic port range moved below 49152 (which makes those reservations land on dev ports). Fixes, all the user's steps in an elevated terminal: `net stop winnat` then `net start winnat` frees the ranges until the next reservation; `netsh int ipv4 set dynamic tcp start=49152 num=16384` restores the default range; `netsh int ipv4 add excludedportrange protocol=tcp startport=<port> numberofports=1` reserves a port for your own use so nothing else takes it.
