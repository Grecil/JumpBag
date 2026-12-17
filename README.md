# JumpBag

**Give your AI agent admin on Windows. Keep the undo.**

JumpBag is an MCP server and CLI for people who run their own PC and would rather be warned than refused: developers, indie hackers, tinkerers. It gives Claude Code, Codex, Cursor or VS Code 43 MCP tools (diagnostic tools that name the cause, not just list data across event logs, drivers, crash dumps, WSL, networking, power and sleep, audio, Group Policy and permissions, raw registry, WMI and event log queries, and an administrator session for commands) plus 116 actions in 28 packs. Nothing is masked. Changes run as transactions that save what they change, verify the result and undo with one command. Risky ones are named in the plan and wait for your yes; nothing is refused.

Not for handing to someone who'd click yes on anything.

```text
You:   "VMware says the hypervisor is in the way. What's using it, and can we turn it off?"
Agent: Calls get_wsl_status -> Windows' hypervisor is running (WSL 2 and Memory Integrity use it).
       Runs: jumpbag plan boot.hypervisor.set state=off
       HAZARD: turning it off also stops WSL 2, Hyper-V, Windows Sandbox and Memory Integrity.
       Tried once on a copy of the boot entry with BitLocker suspended for one restart; if Windows
       doesn't start, the next restart uses the old entry. Run it?
You:   "Yes."
Agent: Starts an admin session (jumpbag session start, one UAC prompt) and runs:
       jumpbag run boot.hypervisor.set state=off --yes
       Committed as 20261205-141022-a3b4c5. Restart to try it.
You:   "Done testing VMware, put WSL back."
Agent: Runs: jumpbag undo 20261205-141022-a3b4c5 --yes
       Undone. Restart, and the hypervisor and WSL 2 are back.
```

## Install

### Before you install: where your data goes

What JumpBag's tools read goes into your conversation, so it goes to your AI provider (Anthropic, OpenAI or whoever runs your model). Nothing is masked: that can include user names, email addresses, Wi-Fi names (yours and your neighbours'), hardware addresses, and secrets stored in environment variables or the registry. Don't install it on a PC where that isn't acceptable.

JumpBag itself has no telemetry and sends nothing anywhere else; only the network tools contact test servers. See the [accepted risks](docs/SAFETY.md#accepted-risks).

### Release zip

Prebuilt self-contained zips are on [Releases](https://github.com/Grecil/jumpbag/releases) with no .NET SDK required: `win-x64` for most PCs, and `win-arm64`, which **has not been tested on an ARM PC yet**. Download the zip, unzip it, and from a normal terminal (not inside the Claude app):

```powershell
.\jumpbag.exe setup
```

> The programs aren't code-signed yet. With Smart App Control on (Windows Security, App & browser control), Windows won't start any of them, so setup can't run: `jumpbag.exe` fails with "An Application Control policy has blocked this file". Turn Smart App Control off to try JumpBag; on some Windows versions it can't be turned back on without reinstalling Windows. SmartScreen may also warn about the download.

JumpBag goes to `%LOCALAPPDATA%\JumpBag\current`, which is put on your PATH, and the MCP server is registered with every AI client it finds: Claude Code (in a terminal or the Claude app's Code tab, with the skill), the Claude app's chat, Cursor, VS Code and Codex. The app's chat gets the diagnosis tools and the admin session but has no shell, so plan, run and undo need the Code tab or another coding client. Setup checks the server answers before it finishes. Restart your client and try `"why is my PC slow?"` or `"what changed since last week?"`. Run it again to update.

Name clients (`setup cursor vscode`) to register only those, add `--service` (from an elevated prompt) for the watcher and `--tray` for the tray icon, and `jumpbag setup --remove` undoes it (`--remove --tray` or `--remove --service` removes just that). On a standard (non-admin) Windows account, run `setup --service` from an elevated prompt and `setup` from your normal account. A copy of `jumpbag.exe` that setup didn't install (a newer download) says when your clients still use another version: run its `setup` to update them.

### Admin rights and optional parts

**Admin rights:** when something needs them, the agent runs `jumpbag session start` and Windows shows you one UAC prompt. For the next 2 hours (or `--for 30m`), `jumpbag exec -- <command>` runs commands with administrator rights for that agent only, and `jumpbag run` and `undo` go through it too. The session takes a checkpoint first, ends early with `jumpbag session end` (or from the tray icon, if you turned it on), and every command is journaled. Or skip the session: start Claude Code (or your terminal) with Run as administrator. Either way there's no per-change dialog. The agent asks you before a hazard (exec refuses one without `--yes`), but the check that actually holds is your client's permission prompt on `jumpbag exec`, `jumpbag run ... --yes` and the rest. Don't auto-approve `jumpbag exec`, `jumpbag run` or `jumpbag rollback`, nor `jumpbag safety-stop clear` and `jumpbag journal resolve`, which lift the stops that wait for you to check the PC.

**Optional, and off unless you ask:** the watcher service, which notices problems as they happen (`--service` on `setup`, or `-Service` on `install.ps1`, from an elevated prompt), and a tray icon that shows its findings as notifications and any open admin session (`--tray`, or `-Tray`). Once on, updates keep them; `--remove --tray` or `--remove --service` (`-Remove -Tray` or `-Remove -Service`) turns one off.

### From source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download). Run from a normal terminal (not inside the Claude app):

```powershell
git clone https://github.com/Grecil/jumpbag.git
cd jumpbag
powershell -NoProfile -ExecutionPolicy Bypass -File .\skill\install.ps1
```

It builds a release and runs `jumpbag setup` from it, installing the same way. To turn on the optional parts as well:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\skill\install.ps1 -Service -Tray
```

## What it covers

### Find the real cause

For a general health check, `get_checkup` runs core diagnostics together and surfaces root causes first (`get_system_overview`, `get_installed_apps`, `get_services`, `get_security_status` and `get_everyday_settings` cover the rest of the baseline).

| Area | Read-only tools | Fix packs / offline CLI |
| --- | --- | --- |
| **Networking** | `diagnose_network`, `get_wifi_details`, `benchmark_network`, `get_network_connections` | `network.*`, `jumpbag network fix` (works offline) |
| **WSL & VMs** | `get_wsl_status`, `jumpbag wsl --error <code>` | `wsl.*` |
| **Crashes & hardware** | `get_crash_history`, `get_hardware_health` | `drivers.rollback*` |
| **Boot, CPU, disk, GPU, power** | `get_boot_performance`, `get_activity`, `get_memory_usage`, `get_kernel_memory`, `get_startup_items`, `get_power_status` | `startup.*`, `services.start-type.set`, `power.plan.set` |
| **Storage & recovery** | `get_disk_usage`, `get_folder_usage`, `get_recovery_options`, `get_user_folders` | `storage.*`, `power.hibernation.disable`, `recovery.winfr.*` |
| **Drivers & devices** | `get_devices` | `drivers.backup`, `drivers.rollback*`, `jumpbag drivers fix` (offline) |
| **Audio, display, camera, BT, print** | `get_audio_devices`, `get_displays`, `get_camera`, `get_bluetooth`, `get_printers` | `audio.default.set`, `display.*`, `printers.*` |
| **Windows Update & repair** | `get_repair_status` | `repair.*`, `updates.*`, `jumpbag repair fix` (offline) |
| **Sharing & RDP** | `get_sharing_status` | `sharing.*` |
| **Accounts, ACLs & policies** | `get_accounts`, `get_permissions`, `get_policies` | `accounts.*`, `permissions.ownership.take` |
| **Developer setup** | `get_dev_environment`, `get_network_connections` | `dev.path.*`, `dev.long-paths.enable`, `dev.developer-mode.enable` |

For anything outside the dedicated collectors, `query_event_log` (any log, Security included), `query_registry` (any hive the process can open) and `query_cim` (any namespace) read what's there, unmasked. The agent can also use its own shell freely. See [docs/insight.md](docs/insight.md) for the full tool reference.

### Try risky things without fear

- **Boot, Defender, compatibility and malware cleanup:** `boot` turns the hypervisor off or on (for VMware, VirtualBox and some anti-cheat), turns test signing on or off, and sets the boot menu's timeout and default system. Boot entry changes are tried once: they boot one time from a copy while the old entry stays the default, with BitLocker suspended for that restart, and are kept only if Windows starts. `compatibility.memory-integrity.*` toggles Memory Integrity. `defender` adds or removes folder exclusions, such as for build output, and turns real-time protection off for a benchmark, with a SYSTEM task that turns it back on by itself. `persistence` puts back Winlogon's shell, removes Image File Execution Options hijacks and clears AppInit_DLLs, where malware hides. `accounts.uac.set` sets the UAC level, `updates.automatic.disable` stops Windows installing updates by itself, and `registry.key-ownership.take` takes a TrustedInstaller key for a tweak, with undo putting its exact owner and permissions back.
- **Checkpoints, rollback and offline fixers:** every JumpBag action saves its undo first, and for shell commands or third-party scripts, `jumpbag checkpoint` saves the system state and `jumpbag rollback` puts it back ([docs/time-machine.md](docs/time-machine.md)). `jumpbag network fix`, `jumpbag repair fix` and `jumpbag drivers fix` work offline without a model, asking before every change.

### See what changed

- **Checkpoints and diff:** `jumpbag diff` compares against any checkpoint to show what changed (from a JumpBag action, the agent's shell, a tweak script or an installer), grouped by area with JumpBag's own actions named. See [docs/time-machine.md](docs/time-machine.md).
- **Live activity:** `get_activity` (`jumpbag activity`) shows what is busy now: CPU, disk I/O, GPU and video memory per process, and Windows background work.
- **Watcher (`get_watcher_findings`, `jumpbag watcher scan`):** `jumpbag watcher scan` replays the last 30 days of event logs against the watcher rules (slow boots paired with recent driver/app/update changes, unclean shutdowns, hardware errors) with no background service required. With the optional service (`jumpbag setup --service` or `install.ps1 -Service`), it runs event-driven `EventLogWatcher` rules with near-zero idle CPU and writes findings locally, for the agent and, with `--tray`, a tray icon. See [docs/watcher.md](docs/watcher.md).

### Make the machine yours, and do it again on the next install

- **Tweak and setup packs:** `debloat` (Store apps), `privacy`, `explorer`, `gaming`, `registry`, `time`, and `keyboard`, along with `dev`, `updates`, `power`, `startup` and `wsl`, all using the same capture/undo engine.
- **Recipes:** `jumpbag recipe export <folder>` turns your journaled settings into a shareable `recipe.yaml` for git; `show`, `drift` and `apply --yes` inspect a recipe, check a PC against it, and replay what's missing on a fresh install. See [docs/recipes.md](docs/recipes.md).

## Nets, not fences

- **Transactions and undo, for JumpBag's actions:** every action saves what it will change to a JSON journal, verifies the result, and rolls back on its own if the check fails. `jumpbag undo <id>` puts a change back later; `jumpbag undo --since <id>` puts back that change and every later one. A failed rollback sets a safety stop that blocks every change until you clear it (`jumpbag safety-stop clear`).
- **Checkpoints, diff and rollback, for everything else:** `jumpbag checkpoint` saves the state tinkering changes (the registry where tweaks live, services, power plans, scheduled tasks, hosts and startup files, boot configuration, optional features, apps, Defender exclusions) in about 15 seconds. `jumpbag diff` then lists what changed since, from the agent's shell, a tweak script or an installer, and names the JumpBag action behind registry and service changes it made. `jumpbag rollback` puts it back, after saving the current state so the rollback can be rolled back too. `jumpbag capture <key|service:name|task:path|file>` saves a single item before a change by hand. See [docs/time-machine.md](docs/time-machine.md).
- **Recipes:** `jumpbag recipe export <folder>` writes the settings in the journal (and, commented out, the commands `exec` ran) as a recipe to keep in a git repository. `jumpbag recipe show <folder | git URL>` prints every step and command before anything runs, `drift` lists what on this PC no longer matches, and `apply --yes` takes a checkpoint and runs each step not already in place. See [docs/recipes.md](docs/recipes.md).
- **Hazards, named and approved:** boot configuration, security protections (Defender, firewall, UAC, VBS), sign-in and malware hiding places (Winlogon, IFEO), core services and boot drivers, Windows' own files and wiping disks are hazards. The plan says what can go wrong and the way back, and the change waits for `--yes`. Nothing is refused for being risky.
- **Dead-man's switch:** network and display changes revert on their own if the PC stops answering, even if the agent dies; elevated runs also arm a `SYSTEM` task for it.
- **Full PowerShell packs:** pack scripts are ordinary PowerShell, no language restrictions; the engine reads them to find hazards before they run.
- **Tested for real:** reversible actions and 20 planted broken-PC scenarios run end to end in Windows Sandbox. See [docs/SAFETY.md](docs/SAFETY.md), including the risks JumpBag accepts on purpose, and [docs/scenarios.md](docs/scenarios.md).

## Tell us how it went

Used JumpBag on a real problem? At the end of the session, paste the prompt in [docs/tester-report.md](docs/tester-report.md) into your agent. It writes a short report on what helped, what was wrong and what was missing, and asks you a few questions. Email the report to grecilunadkat@gmail.com, post it as a [GitHub issue](https://github.com/Grecil/JumpBag/issues/new?title=Tester%20report%3A%20) if you're fine with it being public, or message [@grecil_](https://x.com/grecil_) on X.

## Docs

- Guides: [insight tools](docs/insight.md) · [network](docs/network.md) · [repair & drivers](docs/repair-and-drivers.md) · [WSL](docs/wsl.md) · [dev setup](docs/dev.md) · [sharing](docs/sharing.md) · [checkpoints, diff and rollback](docs/time-machine.md) · [recipes](docs/recipes.md) · [peripherals](docs/peripherals.md) · [settings](docs/settings.md) · [watcher](docs/watcher.md)
- Reference: [SAFETY.md](docs/SAFETY.md) · [pack authoring](docs/pack-authoring.md) · [scenarios](docs/scenarios.md)
- Project: [CHANGELOG.md](CHANGELOG.md) · [CONTRIBUTING.md](CONTRIBUTING.md) · [SECURITY.md](SECURITY.md) · [tester report](docs/tester-report.md)

## License

[Apache 2.0](LICENSE). Each release zip lists the libraries inside it, with their licences, in `THIRD-PARTY-NOTICES.txt`.
