# Read-only tools

The read-only tools let an AI agent explain a Windows PC without changing anything. They have three parts:

- **Collectors** in `src/JumpBag.Core` (Insight, Network, Devices, Peripherals, Settings and the other area folders): plain C# that reads WMI, the registry, event logs, the file system and process lists, and runs a few Windows programs that only report (netsh, pnputil, powercfg). None of them write anything.
- **The MCP server** (`jumpbag-mcp.exe`): exposes each collector as a read-only MCP tool.
- **The Claude Code skill** (`skill/jumpbag/playbooks/insight.md`): tells the model which tool answers which question, and how to explain the results.

The CLI exposes the same data with `jumpbag snapshot`.

## Tools

All 43 tools are listed here. All but three are read-only (the network tools send test traffic and nothing else); `start_session`, `end_session` and `exec` open an administrator session and run commands through it, with the CLI's rules (one UAC prompt, hazards need approval, every command journaled). A test checks that this table lists every tool the server has.

**The PC**

| MCP tool | What it reports |
| --- | --- |
| `get_checkup` | The quick checks at once (about 20 seconds): findings only, upstream causes first (a safety stop, a pending restart, a failing or nearly full system disk, an organisation managing the PC, memory nearly full), then by severity, each with the tool for detail and the actions it names; ends with what wasn't checked |
| `get_system_overview` | Windows version, uptime, PC model, CPU, RAM and modules, GPUs and drivers, disks, volumes, network adapters, battery charge |
| `get_disk_usage` | Free space, Recycle Bin, pagefile and hibernation files, known space users with cleanup hints, biggest profile and AppData folders, largest files |
| `get_folder_usage` | The drill-down (also `jumpbag disk [path]`): one scan of a folder or drive, hidden and system files counted, junctions listed but not followed. Up to 20 hotspots, the deepest folders holding 1% or more, each labeled windows, app, cache, rebuildable, repo, personal or other-account, with its largest items; the largest files anywhere under it. Windows' own folders, caches, rebuildable folders and `.git` are totals and never broken down (asked for a path inside one, it answers with that folder's total); an app's folder is a total unless asked for directly. App data no installed app matches, untouched for 90 days (or a Store package no longer registered), is marked leftover |
| `get_startup_items` | Run keys, Startup folders, Store apps' startup tasks, non-Windows scheduled tasks at boot or logon, and entries whose program no longer exists |
| `get_boot_performance` | Boot times and what slowed them (admin), last boot, Fast Startup, boots and unexpected shutdowns in 30 days |
| `get_memory_usage` | RAM and commit charge, top processes by memory and CPU |
| `get_kernel_memory` | Nonpaged and paged pools against RAM and uptime, the pool tags using most and the driver behind each, for a PC that slows down until restarted |
| `get_activity` | What is busy now: CPU and disk I/O per process, each disk's active % and queue, GPU use per process, Windows' own background work |
| `get_power_status` | Sleep states, plan processor caps and wake timers, processor speed and limits, two weeks of wakes and their sources, what blocks sleep now (admin) |
| `get_installed_apps` | Desktop and Store apps with version, publisher, date and size |
| `get_services` | Services with state, start mode and publisher |
| `get_security_status` | Antivirus, Defender, firewall, Secure Boot, BitLocker, TPM (admin), UAC, Remote Desktop, last Windows update |
| `get_hardware_health` | Disk health, battery wear, stability index, app crashes and their likely causes, blue screens, failed updates |
| `get_watcher_findings` | What the watcher noticed: slow boots and what changed before them, unclean shutdowns, blue screens, disk and hardware errors |
| `query_event_log` | Any event log, the Security log included when run elevated, filtered by source, ID, level and time, with repeats grouped |
| `query_registry` | Any registry key's values and subkeys, down to 5 levels, for settings no focused tool covers. Every hive this process can open (the SAM and SECURITY hives need SYSTEM); every value as it is, binary values as hex |
| `query_cim` | One WQL SELECT in any WMI namespace, every property as it is, capped in rows (50 by default, up to 5,000), columns and time |
| `start_session` | Opens an administrator session: the user sees one UAC prompt, and a checkpoint is taken first. For clients without a shell of their own |
| `session_status` | Whether a session is open, until when, and its checkpoint |
| `end_session` | Ends the session early |
| `exec` | Runs one program with the session's administrator rights and returns its output and exit code. Hazards are refused until the user agrees (`approved`); every command is journaled |

**Repair, crashes and drivers** ([guide](repair-and-drivers.md))

| MCP tool | What it reports |
| --- | --- |
| `get_repair_status` | Component store health, SFC results, pending restarts and why, failed updates with codes explained, boot partitions and WinRE |
| `get_crash_history` | Blue screens told apart from power loss and sleep failures, dumps and live kernel reports, the driver named by triage dump analysis |
| `get_devices` | Problem devices with the code explained, driver ages, older and newer driver versions on the PC |
| `get_recovery_options` | For lost files: SSD or HDD, TRIM, free space, shadow copies (admin), File History, OneDrive, whether winfr is installed |
| `get_user_folders` | Where Desktop, Documents and Pictures really are, and whether OneDrive backs them up |

**Network** ([guide](network.md))

| MCP tool | What it reports |
| --- | --- |
| `diagnose_network` | Each layer from adapter to internet, stopping at the first broken one, then proxy, VPN, firewall, encrypted DNS and reserved port ranges |
| `benchmark_network` | Wi-Fi link and congestion, jitter and loss to the router and the internet, double NAT, DNS speed, optionally speed and bufferbloat |
| `get_wifi_details` | Signal, band, channel, standard, link rates, nearby networks per channel, disconnect history |
| `get_network_connections` | Connections and listening ports by process, with the services inside svchost |
| `get_sharing_status` | Firewall profiles and sharing rules, shares and mapped drives, SMB signing and guest access, Remote Desktop |

**Devices and peripherals** ([guide](peripherals.md))

| MCP tool | What it reports |
| --- | --- |
| `get_displays` | Active and inactive displays, connection, resolution and native resolution, refresh rates, scaling, HDR |
| `get_audio_devices` | Playback and recording devices, the defaults for apps and calls, formats and connections |
| `get_camera` | Each camera and its state, the camera privacy switches, a policy turning cameras off, and which apps are using the camera now |
| `get_bluetooth` | The adapter and driver, whether Bluetooth is on or blocked, airplane mode, the support service, paired devices' state |
| `get_printers` | Printers, the default, stuck jobs with each document and owner, the spooler |

**Accounts, settings and developer setup**

| MCP tool | What it reports |
| --- | --- |
| `get_accounts` | Local and Microsoft accounts, administrators, sign-in settings, UAC, temporary and leftover profiles |
| `get_permissions` | Who owns a file or folder and who may use it, explaining "Access denied" |
| `get_policies` | Group Policy and MDM settings that grey out or revert a setting, and who manages the PC |
| `get_everyday_settings` | Update active hours, restarts and pauses, time zone and clock, languages and keyboards, the Print Screen key |
| `get_dev_environment` | Every PATH entry, which copy of each tool runs and what it hides, package managers, CUDA, long paths, Dev Drives ([guide](dev.md)) |
| `get_wsl_status` | Virtualization, the hypervisor, WSL features, distros and their disks, `.wslconfig` mistakes, other hypervisors ([guide](wsl.md)) |

Every result has a `notes` list that says what was unavailable and why. The CLI shows the same data: `jumpbag snapshot` for the PC sections, and a command per area (`jumpbag network`, `jumpbag wsl`, `jumpbag dev` and so on).

## Administrator rights

The tools work as a normal user. A few details need an elevated process:

- Boot timing and the list of what slowed each boot (the Diagnostics-Performance event log).
- Disk temperature, wear and error counters.
- TPM state.
- Some system folders in the disk scan.

To include them, the agent opens a session (`jumpbag session start`, or the `start_session` tool: one UAC prompt) and runs what needs the rights through `jumpbag exec`; or start Claude Code, or run `jumpbag snapshot`, from a terminal opened with "Run as administrator". The tools are still read-only when elevated.

## Privacy

- JumpBag sends nothing anywhere itself. The MCP server only answers the client that started it.
- Nothing is masked or left out: user and computer names, email addresses, serial numbers, MAC and Bluetooth addresses, Wi-Fi names, environment variables and process command lines come back as they are. Everything the tools return goes to the model client that called them.
- `jumpbag snapshot --redact` masks user and computer names, emails and this PC's addresses, for output you want to post in public.

## Install

From a release, `jumpbag setup` (on a standard, non-admin Windows account: `setup` from your own account, and `setup --service` from an elevated prompt if you want the watcher); from source, `./skill/install.ps1` (needs the .NET 10 SDK), which builds a release and runs the same setup. For Claude Code, setup uses the `claude` CLI on PATH, or the copy the Claude desktop app bundles.

Setup copies the whole release (CLI, MCP server, tray, packs and skill) to its own folder, `%LOCALAPPDATA%\JumpBag\versions\<version>-<date-time>`, and points the junction `%LOCALAPPDATA%\JumpBag\current` to it. `current` goes on your PATH, and every client is registered with `current\jumpbag-mcp.exe` (Claude Code as the user-scoped MCP server `jumpbag`, with the skill in `~\.claude\skills`). Before registering, setup starts the server once and checks it answers, so a server Windows won't run shows up here rather than as a client with no tools. Running setup again updates the install without stopping a server a session is using: that session keeps its version until it ends, new sessions get the new one, and old folders are removed once nothing runs from them. It refuses to replace a different server that is already called `jumpbag`. The tray icon (`--tray`) and the watcher service (`--service`, elevated) are off unless you ask; once on, later setups keep them. See [watcher.md](watcher.md).

Then start a new Claude Code session and ask "explain my PC", "where did my disk space go" or "what slows my boot".

To uninstall: `jumpbag setup --remove` (elevated, if the watcher service is installed) unregisters every client, takes JumpBag off PATH, and removes the tray icon and the service; then delete `versions` and `current` in `%LOCALAPPDATA%\JumpBag` (the rest is your journal and checkpoints).

## Snapshot from the command line

```powershell
dotnet run --project src/JumpBag.Cli -- snapshot --only system,disk --out snapshot.json
```

Options: `--only <sections>`, `--out <file>`, `--disk-budget <seconds>` (default 25), `--redact` (masks names, emails, serial numbers, network names and addresses, for posting in public).

## Known limits

- Microsoft Store apps are listed only when they're registered for you and have a Start menu entry. Frameworks and Windows' own components are left out.
- WinSxS isn't measured: its hard links make simple sizes misleading. `DISM /Online /Cleanup-Image /AnalyzeComponentStore` (admin) reports it accurately.
- The disk scan has a time budget. Results marked `partial` are lower bounds.
- Temperatures other than disk temperature aren't reported. Windows exposes them inconsistently.
