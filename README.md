# JumpBag

**Let your AI agent fix Windows without giving it admin.**

It finds out why something broke and fixes it with undo. The agent reads the facts through read-only tools and changes things only through typed actions that save an undo first. With the JumpBag service installed, you approve each change that needs admin rights, and each Confirm-tier change, in a Windows dialog the agent can't click.

It's built for developers on Windows who use AI coding agents (WSL, PATH, CUDA, Docker, networking), and for the person who fixes friends' and family's PCs.

- **Facts, not guesses.** 38 read-only tools that explain causes, not just list data: why the camera is blocked, which driver is behind a blue screen, which copy of python shadows the one you installed, which layer of the network is broken.
- **"What changed since it last worked?"** `jumpbag watcher scan` replays the last 30 days of event logs through the watcher's rules on a fresh install, with no service needed: slow boots and what changed before them, unclean shutdowns, blue screens, disk and hardware errors, new drivers and updates.
- **Undo, with approval the model can't give itself.** Every change runs as a transaction with a journal entry, rolls back on its own when a check fails, and has a dead-man's switch where it could cut the network. Reversible by default: the 14 irreversible actions (of 100) say so and need approval. Each reversible action with a test case was applied and undone for real in Windows Sandbox ([numbers](#how-changes-stay-safe)).

## Install

No release has been published yet; the steps below are how releases will install. Until then, build from source (next section).

1. From [Releases](https://github.com/Grecil/jumpbag/releases), download `jumpbag-<version>-win-x64.zip` (or `-win-arm64` for ARM PCs such as Snapdragon laptops) and unzip it. It's self-contained: no .NET needed.
2. From a normal terminal (not the Claude app's), in that folder, register it with your clients. `--service` (from an elevated terminal) adds the JumpBag service, so changes that need admin rights are approved in a desktop dialog and the agent never runs elevated:

   ```powershell
   .\jumpbag.exe setup claude-code claude-desktop cursor vscode codex --service
   ```

   Name only the clients you use, or `all` for every one installed. `jumpbag setup --remove ...` undoes it. On a standard account, run `setup --service` from an elevated terminal (it sets up only the service, since that terminal runs as the administrator), then `setup <clients>` from a normal one.

3. Restart the client and ask "why is my PC slow?" or "what changed since last week?".

For Claude Code there's also a plugin with the skill: `/plugin marketplace add Grecil/jumpbag`, then `/plugin install jumpbag@jumpbag`, and set the server path it asks for: `%LOCALAPPDATA%\JumpBag\mcp\current\jumpbag-mcp.exe`, which stays the same across upgrades. Use the plugin or `setup claude-code`, not both. Until signing is set up, Smart App Control and SmartScreen may warn about or block the unsigned programs.

### From source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download). Clone this repository, then from its folder, in a normal terminal (not the Claude app's):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\skill\install.ps1
```

It registers the server with Claude Code. `-ExecutionPolicy Bypass` lets this one run go ahead where Windows blocks script files by default; it doesn't change the policy. For admin changes through the service, from an elevated prompt:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\skill\install.ps1 -Service
```

## Fix a problem

Each line names the read-only tool that finds the cause and the actions that fix it. Ask in plain words; the agent picks the tool. For "something's wrong" or "check my PC", `get_checkup` runs the quick checks at once and puts causes before symptoms.

| Symptom | Finds the cause | Fixes it |
| --- | --- | --- |
| **No internet** | `diagnose_network` (adapter, Wi-Fi, IP, router, DNS, internet, proxy, VPN, firewall; stops at the first broken layer), `get_wifi_details`, `benchmark_network` | `network.dns.*`, `network.proxy.disable`, `network.proxy.winhttp-reset`, `network.ip.automatic`, `network.adapter.restart`, `network.firewall.block-rule.disable`; `jumpbag network fix` works without the model |
| **WSL won't start** | `get_wsl_status` (firmware virtualization, hypervisor, features, distro disks, `.wslconfig` mistakes, VirtualBox and VMware clashes), `jumpbag wsl --error <code>` | `wsl.config.set`, `wsl.config.reset`, `wsl.feature.set`, `wsl.default.set`, `wsl.distro.move`, `wsl.shutdown`, `wsl.update` |
| **Blue screens** | `get_crash_history` (bug check explained, triage dump analysis naming the driver, live kernel reports, power loss told apart), `get_hardware_health` | `drivers.rollback`, `drivers.rollback-display`, `drivers.rollback-network` |
| **Slow boot or slow PC** | `get_boot_performance`, `get_activity`, `get_memory_usage`, `get_kernel_memory` (pool leaks and the driver behind them), `get_startup_items`, `get_power_status` | `startup.*-item.disable`, `services.start-type.set`, `power.plan.set` |
| **Disk full** | `get_disk_usage` | `storage.temp.clear`, `storage.recycle-bin.empty`, `storage.dev-cache.clear`, `storage.disk-cleanup.run`, `storage.storage-sense.enable`, `power.hibernation.disable` |
| **Devices and drivers** | `get_devices` (problem codes explained, driver ages, older versions on the PC) | `drivers.backup`, `drivers.rollback*`; `jumpbag drivers fix` works without the model |
| **Sound, displays, cameras, Bluetooth, printers** | `get_audio_devices`, `get_displays`, `get_camera`, `get_bluetooth`, `get_printers` | `audio.default.set`, `display.refresh-rate.set`, `display.hdr.set`, `printers.default.set`, `printers.queue.clear` |
| **Windows Update and repair** | `get_repair_status` (component store, SFC results, pending restarts, failed updates with codes explained, boot partitions and WinRE) | `repair.dism-restorehealth`, `repair.sfc`, `repair.wu-cache.reset`, `updates.*`; `jumpbag repair fix` works without the model |
| **Sharing and Remote Desktop** | `get_sharing_status` (firewall profiles and rules, SMB signing and guest access, Remote Desktop) | `sharing.network-profile.set`, `sharing.discovery.enable`, `sharing.file-sharing.enable`, `sharing.rdp.enable`, `sharing.rdp.disable` |
| **Accounts and "Access denied"** | `get_accounts`, `get_permissions`, `get_policies` (which policy or MDM greys a setting out) | `accounts.admin.grant`, `accounts.admin.revoke`, `accounts.hello-only.disable`, `permissions.ownership.take` |
| **Developer setup** | `get_dev_environment` (every PATH entry, which tool copy runs and what it hides, CUDA on Windows and in WSL, long paths, Dev Drive), `get_network_connections` (who holds a port), `diagnose_network` (reserved port ranges) | `dev.path.*`, `dev.long-paths.enable`, `dev.developer-mode.enable` |
| **Lost files** | `get_recovery_options`, `get_user_folders` (where Desktop and Documents really are, and whether OneDrive backs them up) | `recovery.winfr.install`, `recovery.winfr.run` |

For the long tail, `query_event_log` reads any event log (not Security), `query_registry` any registry key (not the SAM or SECURITY hives), and `query_cim` runs one WQL SELECT, so the agent never needs a shell just to look; and `get_watcher_findings` shows what the watcher noticed. The full list of tools is in [docs/insight.md](docs/insight.md).

## How changes stay safe

- **No admin shell.** The model never gets one. Changes are typed actions from action packs; their scripts are checked against the commands they declare and run in PowerShell's ConstrainedLanguage mode. A Never list of operations no pack may perform is checked in CI.
- **Transactions.** Each action checks its preconditions, saves what it will change, applies, verifies, and either commits or rolls back, with the rollback itself verified. A failed rollback stops all further changes until you clear it.
- **A journal entry before every change**, so `jumpbag undo` works later (or `jumpbag undo --since <entry>` for a change and everything after it, with one approval), and a **dead-man's switch** that reverts network and display changes if the PC stops answering, even if the agent dies.
- **Approval the model can't give itself.** With the service installed, admin and Confirm-tier changes wait for a Yes in a Windows dialog on your desktop. Standard accounts can't approve admin changes, as with UAC.
- **Proved by round trips.** Every reversible action with a test case is applied for real and undone in Windows Sandbox, and the undo must put back exactly what was saved. Last run on 2026-11-26, on the release build of the current code: 67 passed, 0 failed, 3 correctly refused where they don't apply, and 31 skipped with a stated reason (irreversible, or needing real hardware, a second account or WSL). The run found 4 bugs that unit tests missed.

Details: [SAFETY.md](docs/SAFETY.md).

**The diagnosis is tested too.** 20 broken-PC scenarios plant a real fault in Windows Sandbox (a stale proxy, dead DNS servers, a firewall rule blocking the web, a reserved dev port, PATH shadowing a tool, a `.wslconfig` typo, a camera policy, disabled audio or print services, and more) and check that the tool a person's question leads to names the cause and the fix: 20 of 20 pass (2026-11-26; the first run passed 14, and the gaps it found are fixed). See [scenarios](docs/scenarios.md).

## Also included

Tweak packs for settings people change all the time, with the same undo:

- **debloat**: remove 23 known preinstalled Store apps, restorable from Windows' own copy.
- **privacy**: 9 tweaks, including the advertising ID, suggestions, web search in Start, Recall and activity history.
- **explorer**: 8 tweaks, including file extensions, the classic context menu, and taskbar alignment.
- **gaming**: Game Mode, game recording, GPU scheduling and mouse acceleration.
- **registry**: set or delete any value, with protected keys refused.
- Everyday settings: update active hours and restarts, the time zone and clock, keyboard layouts and the Print Screen key.

## The watcher

`jumpbag watcher scan` needs nothing installed beyond the CLI. To keep watching, `./skill/install.ps1 -Service` adds the `JumpBag` service: event log subscriptions, no polling, and it only writes findings. An optional tray icon (`-Tray`) shows new findings. See [the watcher guide](docs/watcher.md).

## Roadmap

1. The first release: the build, `jumpbag setup` and the release workflow are done; code signing, publishing and the winget submission are next ([releasing](docs/releasing.md)).

**Ideas, not plans:** desired-state specs and drift detection, a community pack registry, and managing many PCs.

How the project got here, phase by phase: [CHANGELOG.md](CHANGELOG.md).

## Build and test

```powershell
dotnet build JumpBag.slnx
dotnet test JumpBag.slnx
dotnet run --project src/JumpBag.Cli -- pack validate packs
```

Pack tests need PowerShell 7 and Pester 5 (`Invoke-Pester -Path packs`). Round trips run in Windows Sandbox with `tests/sandbox/Invoke-RoundTrips.ps1` (`-Release <zip>` tests a release build instead), and `tests/sandbox/Test-Setup.ps1` tests `jumpbag setup` from a release. `build/Publish-Release.ps1` builds the release zips.

## Documentation

- [Read-only tools](docs/insight.md), [network](docs/network.md), [repair and drivers](docs/repair-and-drivers.md), [WSL](docs/wsl.md), [developer setup](docs/dev.md), [sharing](docs/sharing.md), [peripherals](docs/peripherals.md), [settings](docs/settings.md), [the watcher](docs/watcher.md).
- [Safety policy](docs/SAFETY.md), [pack authoring guide](docs/pack-authoring.md), [broken-PC scenarios](docs/scenarios.md) and [releasing](docs/releasing.md).
- [Demand](docs/demand.md): what people ask most about Windows.
- [Contributing](CONTRIBUTING.md) and [security reporting](SECURITY.md).

## License

[Apache 2.0](LICENSE).
