# Changelog

## Unreleased

### Fixed

- **Three boot actions could never run.** `boot.default.set`, `boot.hypervisor.set` and `boot.test-signing.set` stopped at their first check.
- **Turning hibernation on, on a PC that can't hibernate, set off the safety stop** and blocked every later change. It now says the PC can't hibernate and changes nothing.
- **A driver rollback could install a newer driver and set off the safety stop**, when a newer driver was already on the PC but not in use. It's refused now, and `jumpbag drivers fix` says to restart instead.
- **`jumpbag journal` crashed after a boot trial was kept**, until the next restart: the trial's own file in the journal folder was read as a change. It's skipped now.
- **Taking ownership missed files** that don't inherit their folder's permissions, or that administrators can't open, and still reported success. It now takes every item and checks every item.
- **Changing a Windows feature again before restarting** (turning it on, undoing that, then turning it on again) showed DISM's "Error: 50". It now says to restart first.
- **Moving a WSL distro that had just been running failed** with "ERROR_SHARING_VIOLATION": WSL keeps the disk open for about a minute after the distro stops. With no other distro running, WSL is now shut down first, which frees it at once; otherwise the move waits for it, and says what holds the disk if it stays open.
- **`wsl.update` on a PC with no WSL** ran, failed and was recorded as a change that couldn't be rolled back. It now says to install WSL with `wsl --install`, and changes nothing.
- **A copy of JumpBag started inside a folder that looked like its source code** used that folder's action scripts. A release now always uses its own.
- `jumpbag boot status` said a trial change "was kept" even after it was undone. It now says only that nothing is waiting and the trial's copy of the boot entry goes at the next start.
- Answering No to "Keep these display settings?" was reported as a check that "still failed 15 s after the change". It now says the change wasn't kept.
- `SHA256SUMS.txt` has Unix line endings, so `sha256sum -c` can check the downloads.

## 0.1.0-beta.1

The first version, for testers. Give your AI agent admin on Windows, and keep the undo: 43 MCP tools that find the cause of a problem, and 116 actions that save what they change, check the result and undo with one command.

**To install:** download the zip for your PC, unzip it, and run `.\jumpbag.exe setup` from a normal terminal. `jumpbag setup --remove` takes it off again. The [README](https://github.com/Grecil/JumpBag#install) has the details.

### Before you install

- **What the tools read goes to your AI provider, unmasked.** That can include user names, email addresses, Wi-Fi names, hardware addresses, and secrets stored in environment variables or the registry. JumpBag itself has no telemetry.
- **The programs aren't code-signed yet.** With Smart App Control on, Windows won't start them. On some Windows versions, turning it off can't be reversed without reinstalling Windows. SmartScreen or your antivirus may warn too.
- **Back up anything you can't lose**, and don't start with a PC you depend on. Undo can't bring back deleted data without a copy, or a wiped disk ([accepted risks](https://github.com/Grecil/JumpBag/blob/main/docs/SAFETY.md#accepted-risks)).
- **Don't auto-approve `jumpbag exec`, `jumpbag run` or `jumpbag rollback` in your AI client.** Its permission prompt is the check that actually holds.

### Known issues

- **ARM64 is untested.** The `win-arm64` zip is built the same way as the x64 one, but it has not been run on an ARM PC yet. Reports are welcome.
- **You may see more than one UAC prompt.** An administrator session belongs to the agent process that opened it, and some apps restart that process between messages (seen in T3 Code), which ends the session early.
- **Rollback can't put back every Defender setting.** Windows refuses some, such as automatic sample submission. Rollback names what it couldn't restore; `Set-MpPreference` in an administrator terminal sets it.
- **JumpBag doesn't tell you about new versions.** To update, download the new zip and run its `setup`.

### Tell us how it went

Paste the [tester prompt](https://github.com/Grecil/JumpBag/blob/main/docs/tester-report.md) into your agent at the end of a session. Criticism helps most.

### What's in it

- MCP server with 39 read-only tools: checkup, system overview, disk usage and a folder drill-down, startup, boot, memory and kernel memory, activity, crashes, repair status, devices and drivers, network diagnosis, Wi-Fi, benchmark and connections, displays, audio, camera, Bluetooth, printers, power, WSL, developer environment, sharing, accounts, permissions, policies, everyday settings, watcher findings, and `query_event_log`, `query_registry` and `query_cim` for any log, key or WMI class. Nothing is masked. Plus `start_session`, `end_session`, `session_status` and `exec` for administrator work.
- `jumpbag` CLI with 116 reversible and one-off actions in 28 packs (full PowerShell): capture, apply, verify, and rollback on failure, with a journal, `jumpbag undo` and `jumpbag undo --since`.
- Administrator sessions: `jumpbag session start` shows one UAC prompt and starts an elevated broker (2 hours by default, up to 12) that serves only the agent that started it. `jumpbag exec` runs commands with those rights, journaled, with hazards named; `run`, `undo`, `plan`, `checkpoint`, `diff`, `rollback` and the read-only commands go through it. No per-change dialog.
- Checkpoints, diff and rollback for changes made outside JumpBag's actions: the registry where tweaks live, services, power plans, scheduled tasks, hosts and startup files, the boot configuration, optional features, apps and Defender exclusions. `jumpbag capture` saves a single item. Every session starts with a checkpoint.
- Hazards instead of refusals: boot, security protections, sign-in, core services, drivers, Windows' own files, protected keys and wiping disks are named in the plan with the way back, and wait for `--yes`.
- Disk drill-down (`get_folder_usage`, `jumpbag disk`): one scan of a drive or folder, hidden files counted, finds the folders and files that hold the space and labels each: Windows' own, an app's, a cache, rebuildable, a repository, yours, or another account's. Windows' folders, caches and rebuildable folders are totals it won't break down, so a deep tree can't eat the budget. App data no installed app matches is marked as a likely leftover. `storage.files.recycle` sends one item to the Recycle Bin (undo puts it back), `storage.files.delete` deletes for good, and deleting your files or an app's data is a hazard approved one item at a time. `storage.app-cache.clear` clears 20 apps' caches, and Disk Cleanup gains the Defender, Feedback Hub and Diagnostic Data Viewer categories.
- Actions for what the old rules refused: the hypervisor off or on and test signing (tried once on a copy of the boot entry, with BitLocker suspended for that restart), the boot menu's timeout and default system, Defender exclusions and a timed real-time protection pause, cleaning Winlogon, Image File Execution Options and AppInit_DLLs, the UAC level, automatic updates off, and ownership of a protected registry key with an exact undo.
- Recipes: `jumpbag recipe export` writes the settings in the journal as a recipe to keep in a git repository; `show` prints everything it runs, `drift` lists what no longer matches, and `apply` takes a checkpoint and runs what isn't in place.
- Offline fixers: `jumpbag network fix`, `jumpbag repair fix`, `jumpbag drivers fix`.
- Dead-man's switch for network and display changes, backed by a SYSTEM task.
- Background watcher service, and a tray icon that shows findings and ends the admin session. Both are off unless you ask (`jumpbag setup --service`, `--tray`).
- `jumpbag setup` installs a release in its own versioned folder (with `current` on PATH), checks the MCP server answers, and registers it with every AI client it finds: Claude Code (in a terminal or the Claude app's Code tab), the Claude app's chat, Cursor, VS Code and Codex. A copy setup didn't install says when the clients still use another version. `skill/install.ps1` builds a release from source and runs the same setup.
- `jumpbag snapshot --redact` masks names and addresses for posting output in public; the agent always gets it unmasked.
