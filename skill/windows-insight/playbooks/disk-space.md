# Free up disk space

Goal: show where the space went and how much can be safely reclaimed.

1. Call `get_disk_usage`. If `partial` is true and the user wants a full picture, call it again with `budget_seconds` 90.
2. Start with the volumes: free space and percent free for each. Say which drive is the problem.
3. Group what you found into three buckets. Sizes in `knownLocations` overlap with `profileFolders` (Downloads is in both), so never add the two lists together.

   **Safe to clear (quick wins)**
   - Recycle Bin.
   - Temp files (user and Windows), thumbnail cache, crash dumps.
   - Windows Update downloads and the Delivery Optimization cache. Disk Cleanup ("Clean up system files") removes these safely.
   - Browser caches: clear them from the browser's own settings.
   - Developer caches, each with its own command: `npm cache clean --force`, `pip cache purge`, `dotnet nuget locals all --clear`, `go clean -modcache`, `yarn cache clean`, `pnpm store prune`, `conda clean --all`. For Docker, `docker system df` shows what's using space. `docker system prune` removes stopped containers and build cache, and `-a` also removes unused images, so confirm with the user first.

   **Needs a decision**
   - Downloads, Videos and other personal folders, and the largest files. These are the user's own files. Point them out by size; let the user decide.
   - `Windows.old`: only needed to roll back a Windows upgrade. Disk Cleanup removes it.
   - WSL and Docker virtual disks (`.vhdx`): they grow and never shrink on their own, and cleaning inside WSL or Docker doesn't free space on Windows. If another fixed NTFS drive has room, moving them is usually the biggest win. Call `get_wsl_status` for each disk's size and location, then follow the windows-wsl skill's "Putting WSL and Docker on another drive":
     - a distro: `wsl.distro.move` (undo moves it back);
     - Docker Desktop's data: its own Disk image location setting, never a manual file move;
     - future distros: `wsl.config.set key=distributionInstallPath value=<folder>`.
   - `hiberfil.sys`: removing it means turning off hibernation, which also disables Fast Startup.
   - Large app data folders under AppData (for example game launchers or chat apps).

   **Leave alone**
   - `C:\Windows\Installer`, `Package Cache`, WinSxS, `pagefile.sys` and `swapfile.sys`. Deleting these by hand breaks updates, uninstallers or Windows itself.

4. Total only the safe bucket: "About 18 GB can be freed safely; another 25 GB is your own files to review."
5. Give the steps for the biggest two or three wins. The storage pack does two of the safe cleanups itself: `storage.temp.clear` (old temp files) and `storage.recycle-bin.empty` (Confirm). Give exact steps for the rest.
