# The tools

JumpBag's tools let an AI agent look at a Windows PC and explain it. There are three parts:

- **Collectors** (`src/JumpBag.Core`) are plain C#. They read WMI, the registry, event logs, files and the process list. They also run a few Windows programs that only report, such as netsh, pnputil and powercfg. They change nothing in Windows. Only `get_kernel_memory` can write a file, if you ask it to remember a sample: the pool sizes, in JumpBag's own folder.
- **The MCP server** (`jumpbag-mcp.exe`) offers each collector as a tool.
- **The skill** (`skill/jumpbag/playbooks/insight.md`) tells the model which tool answers which question, and how to explain the result.

In a terminal, `jumpbag snapshot` gives the same data for the PC. Each area also has its own command, such as `jumpbag network`, `jumpbag wsl` and `jumpbag dev`.

## Tools

All 44 tools are listed here. 40 of them only read. `diagnose_network`, `benchmark_network` and `get_checkup` send [test traffic](network.md#tools-and-commands), and `get_devices` searches Windows Update if you ask it to. The other four handle an administrator session: `start_session`, `session_status`, `end_session` and `exec`. They follow the same rules as the CLI. You get one UAC prompt, a hazard needs your yes, and the journal records every command.

Every result has a `notes` list. It says what the tool couldn't read, and why.

**The PC**

| MCP tool | What it reports |
| --- | --- |
| `get_checkup` | The quick checks, all at once, in about 20 seconds. It returns findings only. Likely causes come first, such as a safety stop, a waiting restart, a failing or full system disk, or memory that's nearly full. An organisation that manages the PC counts too. The rest follow, worst first. Each finding names the tool with the details and the actions that help. It ends with what it didn't check |
| `get_system_overview` | Windows version, uptime, PC model, CPU, RAM and modules, GPUs and drivers, disks, volumes, network adapters, battery charge |
| `get_disk_usage` | Free space, the Recycle Bin, the pagefile and hibernation file, known space users with cleanup hints, the biggest profile and AppData folders, the largest files |
| `get_folder_usage` | What fills a folder or a drive (also `jumpbag disk [path]`). [More below](#how-the-disk-scan-works) |
| `get_startup_items` | Run keys, Startup folders and the startup tasks of Store apps. Scheduled tasks at boot or sign-in that aren't Windows' own. Entries whose program is gone |
| `get_boot_performance` | Boot times and what slowed them (admin), the last boot, Fast Startup, and the boots of the last 30 days |
| `get_memory_usage` | RAM and commit charge, and the processes that use the most memory and CPU |
| `get_kernel_memory` | The nonpaged and paged pools compared with RAM and uptime, the pool tags that use the most, and the driver behind each. For a PC that gets slower until you restart it |
| `get_activity` | What's busy now: CPU and disk I/O for each process, how active each disk is, GPU use for each process, and Windows' own background work. For an NVIDIA card it also shows the temperature, the power, and whether heat or the power supply slows it down. It shows JumpBag's own load separately, so run it when no other tool is running |
| `get_power_status` | Sleep states, the plan's processor limits and wake timers, processor speed, two weeks of wakes and what caused them, and what blocks sleep now (admin) |
| `get_installed_apps` | Desktop and Store apps with version, publisher, date and size |
| `get_services` | Services with state, start mode and publisher |
| `get_security_status` | Antivirus, Defender, Windows Firewall and other firewall apps, Secure Boot, BitLocker, TPM (admin), UAC, Remote Desktop and the last Windows update. It says which of these are off or out of date |
| `get_hardware_health` | Disk health, battery wear, the stability index, app crashes and their likely causes, failed updates |
| `get_watcher_findings` | What the watcher noticed: slow boots and what changed before them, unclean shutdowns, blue screens, disk and hardware errors |
| `query_event_log` | Any event log, filtered by source, ID, level and time, with repeats grouped. The Security log needs admin rights |
| `query_registry` | The values and subkeys of any registry key, down to 5 levels, for settings that no other tool covers. Values come back as they are, and binary values as hex. Only SYSTEM can open the SAM and SECURITY hives |
| `query_cim` | One WQL SELECT in any WMI namespace. Every property comes back as it is. It limits rows (50 by default, up to 5,000), columns and time |
| `start_session` | Opens an administrator session. The user sees one UAC prompt, and JumpBag takes a checkpoint first. For clients without their own shell |
| `session_status` | Whether a session is open, until when, and its checkpoint |
| `end_session` | Ends the session early |
| `exec` | Runs one program with the session's administrator rights, and returns its output and exit code. It refuses the hazards it recognizes until the user agrees (`approved`), but it [can't recognize them all](SAFETY.md#admin-rights). The journal records every command |

**Repair, crashes and drivers** ([guide](repair-and-drivers.md))

| MCP tool | What it reports |
| --- | --- |
| `get_repair_status` | The health of the component store, SFC results, waiting restarts and why. Failed updates that haven't installed since, with each code explained. Boot partitions and WinRE |
| `get_crash_history` | Blue screens, told apart from power loss and sleep failures. Graphics driver resets, and errors that NVIDIA's driver logged. Dumps and live kernel reports, and the driver that a small dump points to |
| `get_devices` | Devices with a problem, with the code explained. The age of each driver, and older and newer versions on the PC |
| `get_recovery_options` | For lost files: SSD or HDD, TRIM, free space, File History, OneDrive, and whether winfr is installed. With admin rights also shadow copies, restore points and the space they use |
| `get_user_folders` | Where Desktop, Documents and Pictures really are, and whether OneDrive backs them up |

**Network** ([guide](network.md))

| MCP tool | What it reports |
| --- | --- |
| `diagnose_network` | Each layer from the adapter to the internet, up to the first broken one. Then proxy, VPN, firewall, encrypted DNS and reserved port ranges |
| `benchmark_network` | Wi-Fi link and congestion, jitter and loss to the router and the internet, double NAT and DNS speed. Optionally, speed and bufferbloat |
| `get_wifi_details` | Signal, band, channel, standard, link rates, nearby networks on each channel, and past disconnects |
| `get_network_connections` | Connections and listening ports by process, with the services inside svchost |
| `get_sharing_status` | Firewall profiles and sharing rules, shares and mapped drives, SMB signing and guest access, Remote Desktop |

**Devices and peripherals** ([guide](peripherals.md))

| MCP tool | What it reports |
| --- | --- |
| `get_displays` | Active and inactive displays, connection, resolution and native resolution, refresh rates, scaling, HDR |
| `get_audio_devices` | Playback and recording devices, the defaults for apps and calls, formats and connections |
| `get_camera` | Each camera and its state, the camera privacy switches, a policy that turns cameras off, and the apps that use the camera now |
| `get_bluetooth` | The adapter and driver, whether Bluetooth is on or blocked, airplane mode, the support service, and the state of paired devices |
| `get_printers` | Printers, the default, stuck jobs with each document and owner, the spooler |

**Accounts, settings and developer setup**

| MCP tool | What it reports |
| --- | --- |
| `get_accounts` | Local and Microsoft accounts, administrators, sign-in settings, UAC, temporary and leftover profiles |
| `get_permissions` | Who owns a file or folder and who may use it, to explain "Access denied" |
| `get_file_locks` | Which programs have a file open, or a file in a folder, to explain "The file is in use" (also `jumpbag locks <path>`). It closes nothing |
| `get_policies` | Group Policy and MDM settings that grey out or revert a setting, and who manages the PC |
| `get_everyday_settings` | Update active hours, restarts and pauses, time zone and clock, languages and keyboards, the Print Screen key |
| `get_dev_environment` | Every PATH entry, which copy of each tool runs and what it hides, package managers, CUDA, long paths, Dev Drives ([guide](dev.md)) |
| `get_wsl_status` | Virtualization, the hypervisor, WSL features, distros and their disks, `.wslconfig` mistakes, other hypervisors ([guide](wsl.md)) |

A test checks that this page lists every tool that the server has.

## How the disk scan works

`get_folder_usage` scans a folder or a drive once. It counts hidden and system files. It lists junctions but doesn't follow them.

It returns up to 20 hotspots, which are the deepest folders that hold 1% of the space or more. Each has a label: windows, app, cache, rebuildable, repo, personal or other-account. Each also lists its largest items, and the result lists the largest files anywhere in the scan.

For Windows' own folders, caches, rebuildable folders and `.git`, it gives only a total. If you ask for a path inside one, you get that folder's total. For an app's folder, it gives a total unless you ask for that folder directly.

It marks app data as a likely leftover when no installed app matches it and nothing touched it for 90 days. A Store package that's no longer registered counts too.

## Administrator rights

The tools work as a normal user. These details need an elevated process:

- boot times, and what slowed each boot (the Diagnostics-Performance event log)
- disk temperature, wear and error counters
- the state of the TPM
- restore points, shadow copies and the space they use
- some system folders in the disk scan

To get them, the agent opens a session: `jumpbag session start` and the `start_session` tool both show one UAC prompt. Most of JumpBag's own commands, such as `jumpbag snapshot`, then use the session by themselves. `jumpbag network capture` doesn't, so run it through `jumpbag exec`. Don't wrap the others in `jumpbag exec`: `exec` records each command as a change. You can also use "Run as administrator" for the terminal where you start Claude Code or run `jumpbag snapshot`. The tools still only read when they run elevated.

## Privacy

JumpBag sends nothing about you or your PC anywhere. The MCP server answers only the client that started it. The network tools and the checkup send [test traffic](network.md#tools-and-commands), and the checkup asks GitHub for the list of JumpBag's releases.

Nothing is masked or left out. The model client gets user and computer names, email addresses, serial numbers and Wi-Fi names as they are. It also gets MAC and Bluetooth addresses, environment variables and process command lines.

`jumpbag snapshot --redact` is for output that you want to post in public. It puts a placeholder in place of each of these:

| What | Placeholder | What stays |
| --- | --- | --- |
| The names of accounts: yours anywhere, other people's in paths and as `PC\name` | `<user>`, `<user 2>` | Your name, if it's also the brand of the PC |
| The name of the PC and its domain | `<computer>`, `<domain>` | |
| Account IDs (SIDs) | `<sid>` | Windows' own, such as `S-1-5-18` |
| IP addresses | `<private ip>`, `<public ip>`, `<link-local ip>` | `127.0.0.1`, `0.0.0.0`, masks and well-known public DNS servers |
| MAC and Bluetooth addresses | `<address>` | |
| Names that people give to network adapters and VPNs | `<adapter>` | Windows' own names, such as `Wi-Fi` and `Ethernet 2` |
| Wi-Fi names | `<network>` | |
| Volume labels | `<volume>` | |
| Emails and serial numbers | `<email>`, `<serial>` | |

The same thing gets the same placeholder everywhere, so the report still makes sense.

It can't tell what is private in other names. These stay as they are:

- names of files, folders, apps and scheduled tasks, such as the largest files on a disk
- what's on a command line, such as a password or the name of another PC
- a user or PC name of fewer than four letters, outside a path or `PC\name`

So read the result before you post it.

## What setup does

From a release, run `jumpbag setup`. From source, run `./skill/install.ps1`, which needs the .NET 10 SDK, builds a release and runs the same setup. On a standard Windows account, run `setup` as yourself. If you also want the watcher, run `setup --service` from an elevated prompt.

1. Setup copies the release to its own folder, `%LOCALAPPDATA%\JumpBag\versions\<version>-<date-time>`.
2. It points the junction `%LOCALAPPDATA%\JumpBag\current` at that folder, and puts `current` on your PATH.
3. It starts the MCP server once and checks that it answers. If Windows won't run the server, you find out here, and not from a client with no tools.
4. It registers `current\jumpbag-mcp.exe` with every client it finds. For Claude Code, that's the user-scoped MCP server `jumpbag`, and the skill goes in `~\.claude\skills`. Setup uses the `claude` command on your PATH, or the copy inside the Claude desktop app. To pick clients yourself, name them: `jumpbag setup cursor vscode`.

**To update,** run setup again. A session that's open keeps its version until it ends, and new sessions get the new one. Setup removes an old folder once nothing runs from it. If a different server is already called `jumpbag`, setup won't replace it.

**The tray icon** (`--tray`) and **the watcher service** (`--service`, elevated) are off unless you ask. Once they're on, later setups keep them. See [the watcher](watcher.md).

**To uninstall,** run `jumpbag setup --remove`, elevated if the watcher service is installed. It removes JumpBag from every client and from PATH, and removes the tray icon and the service. Elevated, it also deletes JumpBag's SYSTEM tasks in Task Scheduler: the dead-man's switch tasks and the boot trial's task. It keeps the boot trial's task while a boot change still needs a restart, and tells you. Without admin rights, it names the tasks that it can see. If it sees none but JumpBag's task folder is there, it tells you to run it again from an elevated terminal. Then delete `versions` and `current` in `%LOCALAPPDATA%\JumpBag`. The rest of that folder is your journal and checkpoints.

## Snapshot from the command line

```powershell
jumpbag snapshot --only system,disk --out snapshot.json
```

| Option | What it does |
| --- | --- |
| `--only <sections>` | Reads only these sections |
| `--out <file>` | Writes to a file |
| `--disk-budget <seconds>` | Limits the time of the disk scan. The default is 25 |
| `--redact` | [Hides names, addresses and serial numbers](#privacy) |

## Known limits

- A Store app is listed only if it's registered for you and has a Start menu entry. Frameworks and Windows' own components are left out.
- JumpBag doesn't measure WinSxS. Its hard links make a simple size misleading. `DISM /Online /Cleanup-Image /AnalyzeComponentStore` (admin) reports the right number.
- The disk scan has a time limit. A result marked `partial` is a minimum.
- It reports the temperature of disks and NVIDIA cards. Windows isn't consistent about the others, so they show up only on some PCs.
- `get_file_locks` doesn't see a program that only works inside a folder, such as a terminal. It checks at most 5,000 files in a folder.
