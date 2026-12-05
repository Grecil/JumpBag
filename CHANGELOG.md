# Changelog

## Unreleased

First public version.

- MCP server with 38 read-only tools: checkup, system overview, disk usage, startup, boot, memory and kernel memory, activity, crashes, repair status, devices and drivers, network diagnosis, Wi-Fi, benchmark and connections, displays, audio, camera, Bluetooth, printers, power, WSL, developer environment, sharing, accounts, permissions, policies, everyday settings, watcher findings, and `query_event_log`, `query_registry` and `query_cim` for any log, key or WMI class. Nothing is masked. Plus `start_session`, `end_session`, `session_status` and `exec` for administrator work.
- `jumpbag` CLI with 113 reversible and one-off actions in 28 packs (full PowerShell): capture, apply, verify, and rollback on failure, with a journal, `jumpbag undo` and `jumpbag undo --since`.
- Administrator sessions: `jumpbag session start` shows one UAC prompt and starts an elevated broker (2 hours by default, up to 12) that serves only the agent that started it. `jumpbag exec` runs commands with those rights, journaled, with hazards named; `run`, `undo`, `plan`, `checkpoint`, `diff`, `rollback` and the read-only commands go through it. No per-change dialog.
- Checkpoints, diff and rollback for changes made outside JumpBag's actions: the registry where tweaks live, services, power plans, scheduled tasks, hosts and startup files, the boot configuration, optional features, apps and Defender exclusions. `jumpbag capture` saves a single item. Every session starts with a checkpoint.
- Hazards instead of refusals: boot, security protections, sign-in, core services, drivers, Windows' own files, protected keys and wiping disks are named in the plan with the way back, and wait for `--yes`.
- Actions for what the old rules refused: the hypervisor off or on and test signing (tried once on a copy of the boot entry, with BitLocker suspended for that restart), the boot menu's timeout and default system, Defender exclusions and a timed real-time protection pause, cleaning Winlogon, Image File Execution Options and AppInit_DLLs, the UAC level, automatic updates off, and ownership of a protected registry key with an exact undo.
- Recipes: `jumpbag recipe export` writes the settings in the journal as a recipe to keep in a git repository; `show` prints everything it runs, `drift` lists what no longer matches, and `apply` takes a checkpoint and runs what isn't in place.
- Offline fixers: `jumpbag network fix`, `jumpbag repair fix`, `jumpbag drivers fix`.
- Dead-man's switch for network and display changes, backed by a SYSTEM task.
- Background watcher service, and a tray icon that shows findings and ends the admin session.
- `jumpbag setup` installs a release in its own versioned folder (with `current` on PATH), starts the tray at sign-in, checks the MCP server answers, and registers it with every AI client it finds: Claude Code (in a terminal or the Claude app's Code tab), the Claude app's chat, Cursor, VS Code and Codex. A copy setup didn't install says when the clients still use another version. `skill/install.ps1` builds a release from source and runs the same setup.
- `jumpbag snapshot --redact` masks names and addresses for posting output in public; the agent always gets it unmasked.
