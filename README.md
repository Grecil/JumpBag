# JumpBag

A Windows diagnostic MCP server and CLI for fixing broken machines without handing an AI agent an administrator shell.

JumpBag gives Claude Code, Codex, Cursor, or VS Code 38 read-only tools covering Windows internals—event logs, drivers, crash dumps, WSL, networking, power/sleep, audio, Group Policy, and permissions—and routes any system change through typed action packs that capture undo state first, verify the result, and ask you in a Windows desktop dialog before running as `SYSTEM`.

## Install

### From source (today)

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download). Run from a normal terminal (not inside the Claude app):

```powershell
git clone https://github.com/Grecil/jumpbag.git
cd jumpbag
powershell -NoProfile -ExecutionPolicy Bypass -File .\skill\install.ps1
```

To install the background service (required for desktop approval dialogs without running your terminal elevated), run from an elevated prompt:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\skill\install.ps1 -Service
```

Restart Claude Code and try `"why is my PC slow?"` or `"what changed since last week?"`.

### Release zips (upcoming)

Prebuilt self-contained zips (`win-x64` / `win-arm64`) will ship on [Releases](https://github.com/Grecil/jumpbag/releases) with no .NET SDK required. Once unzipped:

```powershell
.\jumpbag.exe setup claude-code claude-desktop cursor vscode codex --service
```

Use `all` for every detected client, or `jumpbag setup --remove ...` to unregister. On a standard (non-admin) Windows account, run `setup --service` from an elevated prompt and `setup <clients>` from your normal account.

For Claude Code's plugin marketplace instead of `setup claude-code`: `/plugin marketplace add Grecil/jumpbag`, then `/plugin install jumpbag@jumpbag` (point it to `%LOCALAPPDATA%\JumpBag\mcp\current\jumpbag-mcp.exe`). Use one or the other, not both.

> Unsigned binaries may trigger SmartScreen or Smart App Control until code signing is in place.

## What it covers

For a general health check, `get_checkup` runs core diagnostics together and surfaces root causes first. `jumpbag watcher scan` replays the last 30 days of event logs against the watcher rules (slow boots paired with recent driver/app/update changes, unclean shutdowns, hardware errors) with no background service required.

| Area | Read-only tools | Fix packs / offline CLI |
| --- | --- | --- |
| **Networking** | `diagnose_network`, `get_wifi_details`, `benchmark_network`, `get_network_connections` | `network.*`, `jumpbag network fix` (works offline) |
| **WSL & VMs** | `get_wsl_status`, `jumpbag wsl --error <code>` | `wsl.*` |
| **Crashes & hardware** | `get_crash_history`, `get_hardware_health` | `drivers.rollback*` |
| **Boot, CPU, disk, GPU, power** | `get_boot_performance`, `get_activity`, `get_memory_usage`, `get_kernel_memory`, `get_startup_items`, `get_power_status` | `startup.*`, `services.start-type.set`, `power.plan.set` |
| **Storage & recovery** | `get_disk_usage`, `get_recovery_options`, `get_user_folders` | `storage.*`, `power.hibernation.disable`, `recovery.winfr.*` |
| **Drivers & devices** | `get_devices` | `drivers.backup`, `drivers.rollback*`, `jumpbag drivers fix` (offline) |
| **Audio, display, camera, BT, print** | `get_audio_devices`, `get_displays`, `get_camera`, `get_bluetooth`, `get_printers` | `audio.default.set`, `display.*`, `printers.*` |
| **Windows Update & repair** | `get_repair_status` | `repair.*`, `updates.*`, `jumpbag repair fix` (offline) |
| **Sharing & RDP** | `get_sharing_status` | `sharing.*` |
| **Accounts, ACLs & policies** | `get_accounts`, `get_permissions`, `get_policies` | `accounts.*`, `permissions.ownership.take` |
| **Developer setup** | `get_dev_environment`, `get_network_connections` | `dev.path.*`, `dev.long-paths.enable`, `dev.developer-mode.enable` |

For anything outside the dedicated collectors, `query_event_log`, `query_registry`, and `query_cim` provide read-only, scoped queries (excluding `Security` logs and `SAM`/`SECURITY` hives). See [docs/insight.md](docs/insight.md) for the full tool reference.

## Safety model

- **Out-of-band confirmation:** With the service running, admin and Confirm-tier changes prompt via a `SYSTEM`-owned Windows dialog (`WTSSendMessage`) that the AI's terminal cannot click or spoof.
- **Constrained pack execution:** Pack scripts only run commands declared in their manifest, are statically checked against a core Never list (parsed via PowerShell's AST), and execute in `ConstrainedLanguage` mode.
- **Transactions & dead-man rollback:** Every reversible action captures prior state to a JSON journal (`jumpbag undo <id>` or `jumpbag undo --since <id>`), verifies post-conditions, and rolls back automatically on failure. Network and display changes arm a `SYSTEM` dead-man task that reverts the change if connectivity drops or you don't confirm. A failed rollback triggers a safety stop (`jumpbag safety-stop clear`).
- **Irreversible actions:** Actions that cannot be undone (`storage.recycle-bin.empty`, `repair.dism-restorehealth`, `repair.sfc`, `wsl.update`, etc.) declare `irreversible: true` and require confirmation.
- **Sandbox verification:** Reversible actions and 20 planted broken-PC scenarios are tested end-to-end inside Windows Sandbox. See [docs/SAFETY.md](docs/SAFETY.md) and [docs/scenarios.md](docs/scenarios.md).

## Also included

- **Tweak packs:** `debloat` (Store apps), `privacy`, `explorer`, `gaming`, `registry`, `time`, and `keyboard`, all using the same capture/undo engine.
- **Background watcher (optional):** `./skill/install.ps1 -Service` runs event-driven `EventLogWatcher` rules with near-zero idle CPU and writes findings locally; add `-Tray` for a tray icon. See [docs/watcher.md](docs/watcher.md).

## Build and test

```powershell
dotnet build JumpBag.slnx
dotnet test JumpBag.slnx
dotnet run --project src/JumpBag.Cli -- pack validate packs
```

- Pack tests (PowerShell 7 + Pester 5): `Invoke-Pester -Path packs`
- Sandbox action round-trips: `tests/sandbox/Invoke-RoundTrips.ps1` (`-Release <zip>` for release archives)
- Sandbox setup test: `tests/sandbox/Test-Setup.ps1`
- Release packaging: `build/Publish-Release.ps1`

## Docs

- Guides: [insight tools](docs/insight.md) · [network](docs/network.md) · [repair & drivers](docs/repair-and-drivers.md) · [WSL](docs/wsl.md) · [dev setup](docs/dev.md) · [sharing](docs/sharing.md) · [peripherals](docs/peripherals.md) · [settings](docs/settings.md) · [watcher](docs/watcher.md)
- Reference: [SAFETY.md](docs/SAFETY.md) · [pack authoring](docs/pack-authoring.md) · [scenarios](docs/scenarios.md)
- Project: [CHANGELOG.md](CHANGELOG.md) · [CONTRIBUTING.md](CONTRIBUTING.md) · [SECURITY.md](SECURITY.md)

## License

[Apache 2.0](LICENSE)
