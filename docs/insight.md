# Read-only insight (phase 1)

Phase 1 lets an AI agent explain a Windows PC without changing anything. It has three parts:

- **Collectors** in `src/Agent.Core/Insight`: plain C# that reads WMI, the registry, event logs, the file system and process lists. Nothing in that folder writes to any of them.
- **The MCP server** (`agent-mcp.exe`): exposes each collector as a read-only MCP tool.
- **The Claude Code skill** (`skill/windows/playbooks/insight.md`): tells the model which tool answers which question, and how to explain the results.

The CLI exposes the same data with `agent snapshot`.

## Tools

| MCP tool | Snapshot section | What it reports |
| --- | --- | --- |
| `get_system_overview` | `system` | Windows version, uptime, PC model, CPU, RAM and modules, GPUs and drivers, disks, volumes, network adapters, battery charge |
| `get_disk_usage` | `disk` | Free space, Recycle Bin, pagefile and hibernation files, known space users with cleanup hints, biggest profile and AppData folders, largest files |
| `get_startup_items` | `startup` | Run keys, Startup folders, non-Windows scheduled tasks at boot or logon, enabled or disabled |
| `get_boot_performance` | `boot` | Boot times and what slowed them (admin), last boot, Fast Startup, boots and unexpected shutdowns in 30 days |
| `get_memory_usage` | `memory` | RAM and commit charge, top processes by memory and CPU, grouped by name |
| `get_activity` | `agent activity` | What is busy now, over about a second: CPU and disk I/O per process, each disk's active % and queue, GPU engine use and video memory per process and GPU, and Windows' own background work actually running |
| `get_power_status` | `agent power` | Sleep states (including Modern Standby), plan processor caps and wake timers, processor speed and limits, temperatures, two weeks of wakes and their sources, devices and tasks allowed to wake the PC, what blocks sleep now (admin) |
| `get_installed_apps` | `apps` | Installed desktop apps with version, publisher, date and size |
| `get_services` | `services` | Services with state, start mode and publisher (non-Microsoft by default) |
| `get_security_status` | `security` | Antivirus, Defender, firewall, Secure Boot, BitLocker, TPM (admin), UAC, Remote Desktop, last Windows update |
| `get_hardware_health` | `health` | Disk health (temperature, wear and errors need admin), battery wear, stability index, crashes, blue screens, failed updates |
| `get_recovery_options` | `recovery` | For lost files: drive types (SSD or HDD), TRIM, file systems, free space, shadow copies (admin), Recycle Bin, File History, OneDrive, whether winfr is installed |

Every result has a `notes` list that says what was unavailable and why.

The network tools (`diagnose_network`, `get_wifi_details`, `get_network_connections`) arrived in phase 4 and are described in [network.md](network.md).

## Administrator rights

The tools work as a normal user. A few details need an elevated process:

- Boot timing and the list of what slowed each boot (the Diagnostics-Performance event log).
- Disk temperature, wear and error counters.
- TPM state.
- Some system folders in the disk scan.

To include them, start Claude Code, or run `agent snapshot`, from a terminal opened with "Run as administrator". The tools are still read-only when elevated.

## Privacy

- Collected data stays on the PC. The MCP server only answers the agent that started it.
- Before output, every string is masked: the profile path becomes `C:\Users\<user>`, `COMPUTER\user` becomes `<computer>\<user>`, the computer name becomes `<computer>`, and email addresses become `<email>`. The user name is only masked inside paths and `DOMAIN\user` forms, so words that happen to match it (such as the PC maker) stay readable.
- Serial numbers, MAC addresses and Wi-Fi network names are never collected.
- `agent snapshot --no-redact` turns masking off for local debugging.

## Install for Claude Code

Needs the .NET 10 SDK and Claude Code: either the `claude` CLI on PATH, or the Claude desktop app, which bundles it. The script finds either, or takes `-Claude <path>`.

```powershell
./skill/install.ps1
```

The script publishes `agent-mcp.exe` to its own versioned folder, `%LOCALAPPDATA%\Agent\mcp\<date-time>`, registers it as the user-scoped MCP server `agent`, publishes the CLI to `%LOCALAPPDATA%\Agent\cli`, copies the packs, and copies every skill to `~\.claude\skills`. Running it again updates the install without stopping a server a session is using: that session keeps its version until it ends, new sessions get the new one, and old folders are removed once nothing runs from them. It refuses to replace a different server that is already called `agent`.

Then start a new Claude Code session and ask "explain my PC", "where did my disk space go" or "what slows my boot".

To uninstall: `claude mcp remove agent -s user`, then delete `%LOCALAPPDATA%\Agent` and the `windows-*` folders in `~\.claude\skills`.

## Snapshot from the command line

```powershell
dotnet run --project src/Agent.Cli -- snapshot --only system,disk --out snapshot.json
```

Options: `--only <sections>`, `--out <file>`, `--disk-budget <seconds>` (default 25), `--no-redact`.

## Known limits

- Microsoft Store (MSIX) apps aren't listed yet.
- WinSxS isn't measured: its hard links make simple sizes misleading. `DISM /Online /Cleanup-Image /AnalyzeComponentStore` (admin) reports it accurately.
- The disk scan has a time budget. Results marked `partial` are lower bounds.
- Temperatures other than disk temperature aren't reported. Windows exposes them inconsistently.
