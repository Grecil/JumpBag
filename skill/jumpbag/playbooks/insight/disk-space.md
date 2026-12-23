# Free up disk space

Goal: find where the space went, down to the folders and files that hold it, and reclaim what's safe without touching anything that's the user's or an installed app's.

1. Call `get_disk_usage` for the survey: free space per volume, the Recycle Bin, pagefile and hibernation files, and the known places with their cleanup hints. Say which drive is the problem.
2. Drill down with `get_folder_usage`, once on the problem drive (`path` "C:\", `budget_seconds` 90 for a whole drive) or on the biggest folder the survey showed. It counts every file, hidden and system ones included, and returns up to 20 hotspots: the deepest folders where the space sits, each labeled, with its largest items, plus the largest files anywhere.
   - Call it again only for a hotspot whose `breakdown` is `folders` and that's big enough to matter (a few GB, or 5% of the drive). Three calls in all is plenty. A hotspot labeled `app` (breakdown `none`) is one app's folder: look inside only when the user asks what's in it.
   - Folders labeled `windows`, `cache`, `rebuildable`, `repo` and `other-account` are never broken down, and asking for a path inside one returns the same total. Don't work around it with your shell: no recursive `Get-ChildItem`, `dir /s` or `du` over a drive or AppData. That costs far more and misses the hidden files the tool counts.
   - `partial` means the budget ran out; the sizes are lower bounds. Ask again with a larger budget only if the answer depends on it.
3. Group what you found by label. `knownLocations` (survey) and hotspots (drill-down) overlap, so never add one list to the other.

   **Safe to clear (quick wins)**
   - `cache`: each detail names its action. Temp files: `storage.temp.clear`. Apps' caches: `storage.app-cache.clear app=<id>` (browsers, VS Code, Discord, Slack, Spotify, Steam, Epic, JetBrains, NVIDIA/AMD/DirectX shader caches, PowerToys and OneDrive logs, Remote Desktop's cache, downloaded certificate lists, Bun and NuGet). It's refused while the app runs, so ask the user to close it. Package caches: `storage.dev-cache.clear cache=npm|pip|nuget|gradle|cargo|go|yarn|pnpm`, Maven: `storage.maven-cache.clear` (Confirm tier, since it also deletes packages the user built themselves), or the tools' own commands (`npm cache clean --force`, `pip cache purge`, `dotnet nuget locals all --clear`, `go clean -modcache`, `conda clean --all`). Docker: `docker system df` shows what uses space. `docker system prune` removes stopped containers and build cache, and `-a` also removes unused images, so confirm with the user first.
   - `rebuildable` (`node_modules`, virtual environments, build output): `storage.files.recycle path=<folder>`. No yes needed, but say what puts it back (the detail says: `npm install`, `dotnet build` ...).
   - The Recycle Bin, and Windows' own leftovers through Disk Cleanup (Confirm tier, reports the space freed): `storage.disk-cleanup.run category=` `"Update Cleanup"` (older updates can no longer be uninstalled), `"Delivery Optimization Files"`, `"Temporary Files"`, `"Windows Error Reporting Files"`, `"Windows Defender"` (scan history), `"Feedback Hub Archive log files"`, `"D3D Shader Cache"`, `"Thumbnail Cache"`. A `windows` hotspot lists what's notable `inside` it, with the category that frees it.
   - Together these cover what Microsoft PC Manager's Deep cleanup offers (browser and app caches, Windows' items, the Recycle Bin). Usage traces aren't disk space and aren't offered.

   **Needs a decision**
   - `personal`: the user's own files (and anything not recognized). Point out the biggest by size and let the user decide. Never suggest deleting them; act only on items the user names.
   - App data with `leftover` set: it looks left by an uninstalled app (no installed app matches its name and nothing in it changed for 90 days, or its Store package is gone). It's still a guess: list each with its size, path and the leftover reason, and ask about each one on its own. Never ask "delete all of these?".
   - `System Volume Information` is big: restore points and shadow copies. `get_recovery_options` with administrator rights shows what they use, their limit and each restore point. The user lowers the limit in System Protection, Configure. Windows then deletes the oldest ones, so say that first.
   - `Windows.old`: only needed to roll back a Windows upgrade. `storage.disk-cleanup.run category="Previous Installations"` removes it (the rollback option goes with it).
   - Blue-screen dumps (`MEMORY.DMP`, minidumps): look into them first (`get_crash_history`), then the "System error memory dump files" and "System error minidump files" categories.
   - WSL and Docker virtual disks (`.vhdx`): they grow and never shrink on their own, and cleaning inside WSL or Docker doesn't free space on Windows. If another fixed NTFS drive has room, moving them is usually the biggest win. Call `get_wsl_status` for each disk's size and location, then follow the wsl playbook's "Putting WSL and Docker on another drive":
     - a distro: `wsl.distro.move` (undo moves it back);
     - Docker Desktop's data: its own Disk image location setting, never a manual file move;
     - future distros: `wsl.config.set key=distributionInstallPath value=<folder>`.
   - `hiberfil.sys`: removing it means turning off hibernation (`power.hibernation.disable`), which also disables Fast Startup.
   - `repo` (`.git`): history that may exist nowhere else. `git gc` shrinks it; deleting it is the user's call.

   **Leave alone**
   - `windows` folders, except through the Disk Cleanup categories their details name. `C:\Windows\Installer`, `Package Cache`, WinSxS, `pagefile.sys` and `swapfile.sys` break updates, uninstallers or Windows itself when deleted by hand.
   - `app` without `leftover`: an installed app's program or data. To get the space back, uninstall the app (Settings > Apps), or clear its cache if the catalog has one.
   - `other-account`: that account's files.

4. Deleting a file or folder: `storage.files.recycle path=<path>`, never `Remove-Item` or `del`. It moves the item to the Recycle Bin, `jumpbag undo` puts it back, and its plan names the hazard (your files, an app's data, Windows' own, another account's). Run one item per run, and pass `--yes` only after the user said yes to that item. Tell the user the space comes back once the Recycle Bin is emptied (`storage.recycle-bin.empty`, Confirm tier). If it's refused as too big for the Recycle Bin, `storage.files.delete` deletes for good (Confirm tier): say it can't be undone, and run it only on a fresh yes.
5. Total only the safe bucket: "About 18 GB can be freed safely; another 25 GB is your own files to review."
6. Give the steps for the biggest two or three wins, as storage pack actions where one exists. Give exact steps for the rest.
7. If space keeps running out, offer `storage.storage-sense.enable` (Auto + undo), so Windows clears temp files and the Recycle Bin by itself when space runs low.
