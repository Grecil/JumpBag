# Changelog

## Unreleased

### Fixed

- **`jumpbag exec` ran some risky commands without a warning.** Now it also asks first when a command deletes restore points, backups or a WSL distro, or turns off BitLocker. It checks the settings in a `.reg` file before an import, and the files that `Get-ChildItem` pipes to `Remove-Item`. It still can't recognize every risky command, and the docs now say so. Keep your AI client's permission prompt on.

- **The watcher service could write to another account's folder.** Any account on the PC could put its own folder or link where the service keeps its data, before the service first started. Now the service moves that aside and makes its own. This affects you only if you installed the watcher (`jumpbag setup --service`).
- The docs now list [all the test traffic](https://github.com/Grecil/JumpBag/blob/main/docs/network.md#tools-and-commands) that a network check sends, and where it goes. They used to name one web request.

### Removed

- The Claude Code plugin files. `jumpbag setup` already does what they did.

## 0.1.0-beta.2

This version fixes 12 bugs in 0.1.0-beta.1. Nothing else changed, apart from clearer docs. If you have beta.1, please update.

**To install or update:** download the zip for your PC, unzip it, and run `.\jumpbag.exe setup` from a normal terminal. Setup keeps your settings, the list of changes and their undo. The [README](https://github.com/Grecil/JumpBag#install) has the details.

### Fixed

- **Three boot actions never ran.** `boot.default.set`, `boot.hypervisor.set` and `boot.test-signing.set` stopped at their first check.
- **Turning on hibernation set off the safety stop** on a PC that can't hibernate, and that blocked every later change. Now it says that the PC can't hibernate, and changes nothing.
- **Some driver rollbacks set off the safety stop.** If a newer driver was on the PC but not in use, the rollback installed that one. Now it refuses, and `jumpbag drivers fix` tells you to restart instead.
- **`jumpbag journal` crashed** after a boot change was kept, until the next restart. It read the boot trial's own file as a change. Now it skips that file.
- **Taking ownership missed some files and still reported success.** It missed files that don't inherit their folder's permissions, and files that administrators can't open. Now it takes every item and checks every item.
- **Changing a Windows feature twice before a restart** showed DISM's "Error: 50". Now it tells you to restart first.
- **Moving a WSL distro failed if the distro had just been running**, with "ERROR_SHARING_VIOLATION". WSL keeps the disk open for about a minute after a distro stops. If no other distro is running, JumpBag now shuts WSL down, which frees the disk at once. Otherwise the move waits up to 90 seconds, then tells you that another distro keeps WSL running.
- **`wsl.update` failed on a PC without WSL**, and the journal recorded it as a change that couldn't be rolled back. Now it tells you to run `wsl --install`, and changes nothing.
- **JumpBag could run another folder's scripts.** If you started it inside a folder that looked like its source code, it used the action scripts there. A release now always uses its own.
- `jumpbag boot status` said that a boot change "was kept" even after you undid it. Now it says only that nothing is waiting, and that the trial's copy of the boot entry goes at the next start.
- If you answered No to "Keep these display settings?", JumpBag reported a check that "still failed 15 s after the change". Now it says that the change wasn't kept.
- `SHA256SUMS.txt` has Unix line endings, so `sha256sum -c` can check the downloads.

### Before you install

- **Your AI provider sees what the tools read.** Nothing is masked. It can include user names, Wi-Fi names, and secrets stored in environment variables or the registry. JumpBag itself has no telemetry.
- **The programs aren't code-signed yet.** SmartScreen or your antivirus may warn you. With Smart App Control on, Windows won't start them. Some versions of Windows can't turn Smart App Control on again without a reinstall.
- **Undo has limits.** It can't bring back a wiped disk, or deleted data that has no copy. See the [accepted risks](https://github.com/Grecil/JumpBag/blob/main/docs/SAFETY.md#accepted-risks).
- **Keep your AI client's permission prompt on** for `jumpbag exec`, `jumpbag run` and `jumpbag rollback`. That's where you approve changes.

### Known issues

- **The ARM64 version is untested.** It hasn't run on an ARM PC yet. If you try it, tell us how it went.
- **You may see more than one UAC prompt.** An admin session belongs to the agent process that opened it. Some apps restart that process between messages, which ends the session early. We saw this in T3 Code.
- **Rollback can't restore every Defender setting.** Windows refuses some, and rollback names them. To set one yourself, use `Set-MpPreference` in an admin terminal.
- **`get_repair_status` can miss failed updates.** It reads only one of the two logs where Windows records them.
- **`get_activity` counts JumpBag's own work.** Right after a checkup, the processor looks busier than it is.
- **JumpBag doesn't tell you about new versions.**

### Tell us how it went

Paste the [tester prompt](https://github.com/Grecil/JumpBag/blob/main/docs/tester-report.md) into your agent at the end of a session. Criticism helps most.

## 0.1.0-beta.1

The first version, for testers. JumpBag gives your AI agent 43 MCP tools, most of them for finding the cause of a problem, and 116 actions that change things. Most actions can be undone with one command.

**To install:** download the zip for your PC, unzip it, and run `.\jumpbag.exe setup` from a normal terminal. To uninstall, run `jumpbag setup --remove`. The [README](https://github.com/Grecil/JumpBag#install) has the details.

### Before you install

- **Your AI provider sees what the tools read.** Nothing is masked. It can include user names, email addresses, Wi-Fi names, hardware addresses, and secrets stored in environment variables or the registry. JumpBag itself has no telemetry.
- **The programs aren't code-signed yet.** SmartScreen or your antivirus may warn you. With Smart App Control on, Windows won't start them. Some versions of Windows can't turn Smart App Control on again without a reinstall.
- **Back up what you can't lose.** Undo can't bring back a wiped disk, or deleted data that has no copy. See the [accepted risks](https://github.com/Grecil/JumpBag/blob/main/docs/SAFETY.md#accepted-risks).
- **Keep your AI client's permission prompt on** for `jumpbag exec`, `jumpbag run` and `jumpbag rollback`. That's where you approve changes.

### Known issues

- **The ARM64 version is untested.** The `win-arm64` zip is built the same way as the x64 one, but it hasn't run on an ARM PC yet. If you try it, tell us how it went.
- **You may see more than one UAC prompt.** An admin session belongs to the agent process that opened it. Some apps restart that process between messages, which ends the session early. We saw this in T3 Code.
- **Rollback can't restore every Defender setting.** Windows refuses some, such as automatic sample submission. Rollback names the ones it couldn't restore. To set one yourself, use `Set-MpPreference` in an admin terminal.
- **JumpBag doesn't tell you about new versions.** To update, download the new zip and run its `setup`.

### Tell us how it went

Paste the [tester prompt](https://github.com/Grecil/JumpBag/blob/main/docs/tester-report.md) into your agent at the end of a session. Criticism helps most.

### What's in it

- **39 read-only MCP tools.** They cover the whole PC:
  - A quick check of everything (`get_checkup`), a system overview, disk space, startup, boot, memory and current activity.
  - Crashes, hardware health, repair status, devices and drivers.
  - Network diagnosis, Wi-Fi, benchmarks and connections.
  - Displays, audio, cameras, Bluetooth, printers and power.
  - WSL, developer tools, sharing, accounts, permissions, policies and everyday settings.
  - Any event log, registry key or WMI class, with `query_event_log`, `query_registry` and `query_cim`.
- **4 MCP tools for admin work:** `start_session`, `end_session`, `session_status` and `exec`.
- **116 actions in 28 packs, run with the `jumpbag` command.** Each action that can be undone saves the old state, makes the change, and checks it. If the check fails, it rolls back. `jumpbag undo` and `jumpbag undo --since` put changes back later.
- **Admin sessions.** `jumpbag session start` shows one UAC prompt. The session lasts 2 hours by default and 12 at most, and serves only the agent that started it. `jumpbag exec` runs commands with admin rights and records each one.
- **Checkpoints, diff and rollback** for changes made outside JumpBag's actions. They cover:
  - the registry keys where tweaks live
  - services, power plans and scheduled tasks
  - the hosts file and startup files
  - the boot configuration, optional features, apps and Defender exclusions
  
  Every session starts with a checkpoint. `jumpbag capture` saves a single item.
- **Warnings instead of refusals.** A plan names each hazard and the way back, and waits for your yes. Hazards include boot settings, protections, sign-in, core services, drivers, Windows' own files and wiping a disk.
- **A disk drill-down** (`get_folder_usage`, `jumpbag disk`). One scan finds the folders and files that take the space. It labels each one: Windows, an app, a cache, rebuildable, a repository, yours, or another account's. It also marks app data that an uninstalled app probably left.
- **Cleanup actions.** `storage.files.recycle` sends one item to the Recycle Bin, and undo puts it back. `storage.files.delete` deletes for good. `storage.app-cache.clear` clears the caches of 20 apps.
- **Boot changes tried once.** Turning the hypervisor on or off, and test signing, go on a copy of the boot entry first. BitLocker is suspended for that one restart.
- **Actions for protected settings:**
  - the boot menu's timeout and default system
  - Defender exclusions, and a timed pause of real-time protection
  - Winlogon, Image File Execution Options and AppInit_DLLs, where malware hides
  - the UAC level, automatic updates, and the ownership of a protected registry key
- **Recipes.** `jumpbag recipe export` writes the settings you changed to a file you can keep in git. `show` prints everything it runs, `drift` lists what no longer matches, and `apply` runs what isn't in place.
- **Offline fixers:** `jumpbag network fix`, `jumpbag repair fix` and `jumpbag drivers fix`.
- **A dead-man's switch** for network and display changes. If you lose the connection or can't see the screen, the change is reverted.
- **A background watcher and a tray icon.** Both are off unless you ask (`jumpbag setup --service`, `--tray`).
- **Setup.** `jumpbag setup` installs the release in its own folder and checks that the MCP server answers. Then it connects JumpBag to every AI client it finds: Claude Code, the Claude app, Cursor, VS Code and Codex. `skill/install.ps1` does the same from source.
- **`jumpbag snapshot --redact`** masks names and addresses, for output you want to post in public.
