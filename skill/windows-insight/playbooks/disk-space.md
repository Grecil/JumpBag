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
   - Developer caches, each with its own command: `npm cache clean --force`, `pip cache purge`, `dotnet nuget locals all --clear`, `go clean -modcache`, `yarn cache clean`, `pnpm store prune`, `conda clean --all`, and for Docker `docker system prune` (add `-a` to also remove unused images).

   **Needs a decision**
   - Downloads, Videos and other personal folders, and the largest files. These are the user's own files. Point them out by size; let the user decide.
   - `Windows.old`: only needed to roll back a Windows upgrade. Disk Cleanup removes it.
   - WSL and Docker virtual disks (`.vhdx`): they grow and never shrink on their own. Cleaning inside WSL or Docker doesn't free space on Windows until the disk is compacted. The WSL pack (phase 6) will automate that.
   - `hiberfil.sys`: removing it means turning off hibernation, which also disables Fast Startup.
   - Large app data folders under AppData (for example game launchers or chat apps).

   **Leave alone**
   - `C:\Windows\Installer`, `Package Cache`, WinSxS, `pagefile.sys` and `swapfile.sys`. Deleting these by hand breaks updates, uninstallers or Windows itself.

4. Total only the safe bucket: "About 18 GB can be freed safely; another 25 GB is your own files to review."
5. Give the steps for the biggest two or three wins. The storage pack (phase 2) will do the safe cleanups automatically, with undo.
