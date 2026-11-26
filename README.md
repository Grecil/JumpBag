# Agent (working name)

An open-source AI system administrator for Windows. It knows your PC in detail, turns plain-language requests into verified changes, and can undo every change it makes.

Safety comes from reversibility, not from trusting the model. The model never gets a raw admin shell. Every change is a typed action from an **action pack**, runs as a transaction (capture, apply, verify, then commit or roll back), and rolls back on its own when a check fails, even offline.

> **Status: phase 8 (the watcher) in progress.** The agent can explain your PC (phase 1), make reversible changes (phases 2 and 3), diagnose and fix network problems (phase 4), repair Windows, explain crashes and roll drivers back (phase 5), fix WSL, virtualization and developer setup (phase 6), share files and fix sign-in and permissions (phase 7), and now watch the event logs and explain what goes wrong (phase 8).

## What works today

**Phase 8: the watcher** (in progress, [guide](docs/watcher.md))

- Watcher rules in each pack's `rules/` folder: events in a window, boots much slower than usual (explained by what slowed them and what changed since the boot before), and changes (drivers, services, apps, updates, Windows features). 14 rules so far, from unclean shutdowns and blue screens to disk and hardware errors.
- The `AgentWatcher` service (`skill/install.ps1 -Service`): event log subscriptions, no polling (0 ms of CPU in 9 idle minutes on the test PC); the watcher only writes findings.
- The same service runs changes that need administrator rights, each only after a Yes in a Windows dialog at the desktop, so Claude Code no longer needs to run elevated ([how](docs/SAFETY.md#how-changes-run)).
- `get_watcher_findings`, `agent findings` and `agent watcher scan` (a read-only replay of the last 30 days through the rules).
- The tray icon (`skill/install.ps1 -Tray`): coloured by the worst new finding, a notification for each new one, and a findings window with "Copy for Claude".

**Phase 7: sharing and access** (done, [guide](docs/sharing.md))

- `get_sharing_status` and `agent sharing`, read-only: each network's firewall profile, whether the file sharing, discovery and Remote Desktop firewall rules are on and for which profiles, shares and mapped drives, SMB signing and guest settings (why a NAS stops working on Windows 11 24H2), SMB1, and Remote Desktop (edition, NLA, port, Credential Guard and saved passwords).
- **sharing** pack: set a network Private or Public, turn on discovery and file sharing for Private networks only, and turn Remote Desktop on (NLA kept, never open on Public networks) or off, all with undo. SMB1 is never turned on.
- The **sharing** playbook.
- Accounts: `get_accounts` (local and Microsoft accounts, administrators, sign-in settings, UAC, temporary and leftover profiles) and the **accounts** pack (allow removing the PIN, give or take admin rights, never demoting the signed-in or last admin), with the **accounts** playbook.
- Ownership and permissions: `get_permissions` explains "Access denied", and `permissions.ownership.take` makes you the owner of data from another PC or an old drive. Every item's owner and permissions are saved, and undo restores them exactly, including owners this PC can't name.

**Everyday settings** (beside the phases, [guide](docs/settings.md))

- `get_everyday_settings` and `agent settings`, read-only: Windows Update active hours, restart reminders, pauses and policies; the time zone and automatic time; the Print Screen key; languages and keyboards, with a search for layout ids.
- **updates** pack (active hours, a warning before restarting, no restart while signed in, pausing for 1 to 5 weeks), **time** pack (time zone, automatic time zone, sync the clock now) and **keyboard** pack (add or remove a keyboard without touching the display language, what Print Screen does), all with undo.
- The **settings** playbook.

**Phase 6: WSL, VMs and developer** (in progress, [guide](docs/wsl.md))

- `get_wsl_status` and `agent wsl [--error <text>]`, read-only and without starting WSL: firmware virtualization, the hypervisor and what keeps it on, the features WSL needs, each distro (version, disk size, a missing or compressed disk), `.wslconfig` mistakes WSL ignores silently, Docker's data disk, and VirtualBox, VMware and Android emulators that clash with Hyper-V. Pass an error code or message to get its meaning, causes and fixes, checked against this PC.
- **wsl** pack: change or reset `.wslconfig` settings with exact undo, set the default distro, move a distro to another drive and back, turn virtualization features on or off, stop or update WSL, and remove a distro whose disk is already gone. Packs reach `wsl.exe` only through a cmdlet that runs fixed management operations, never Linux commands.
- The **wsl** playbook.
- Developer setup ([guide](docs/dev.md)): `get_dev_environment` and `agent dev` show every PATH entry, which copy of python, node, java, git and other tools runs and what it hides, Store placeholders, package managers, the NVIDIA GPU with its CUDA support (on Windows and for WSL), long paths, Developer Mode and Dev Drives. The **dev** pack removes PATH repeats and dead entries or puts a folder first, with exact undo, and turns on long paths and Developer Mode. The **dev** playbook covers PATH, CUDA for PyTorch, and Dev Drive.

**Phase 5: repair and drivers** (in progress, [guide](docs/repair-and-drivers.md))

- Read-only tools: `get_repair_status` (component store, SFC results, pending restarts, failed updates with codes explained), `get_crash_history` (blue screens told apart from power loss and sleep failures, dumps and live kernel reports decoded), `get_devices` (problem devices explained, driver ages, older and newer versions on the PC).
- **repair** pack: DISM RestoreHealth, SFC, and a Windows Update cache reset with undo.
- **drivers** pack: back up all drivers, and roll a device back to its previous driver with undo; network and graphics rollbacks have a dead-man's switch.
- The **drivers** playbook, and the repair and blue-screen skills updated to use the new tools.
- Displays, audio and printers ([guide](docs/peripherals.md)): `get_displays`, `get_audio_devices`, `get_printers`; refresh rate and HDR changes confirmed on screen like Windows does, the default audio device for apps and calls, the default printer, and stuck print queues. The **peripherals** playbook.

**Phase 4: network** (done: four planted faults found and fixed in Windows Sandbox, [guide](docs/network.md))

- A diagnosis ladder in plain code: adapter, Wi-Fi link, IP address, router, DNS, internet, then proxy, VPN and firewall. It stops at the first broken layer and suggests the fix as an action.
- Read-only MCP tools: `diagnose_network`, `get_wifi_details` (signal, channel congestion, disconnect history) and `get_network_connections` (connections and listening ports by process), plus `agent network` commands.
- **network** pack: clear the DNS cache, set or reset DNS servers, turn off a broken proxy, switch an adapter back to DHCP, reconnect an adapter, and turn off a firewall block rule. Changes that could cut the connection have a dead-man's switch.
- `benchmark_network` and `agent network benchmark`: Wi-Fi channel width and congestion, jitter and loss to the router and the internet, double NAT, DNS speed, and optionally speed and bufferbloat, with bottlenecks ranked by who can fix them and a before/after comparison.
- `agent network fix`: when the internet is down and the coding agent can't be reached, the same diagnosis and fixes work offline, asking before each change.
- `agent repair fix` and `agent drivers fix`: the same step-by-step fixing for a damaged Windows (restart, DISM, SFC, the Windows Update cache) and for devices broken by a driver update (rollback), without the model.
- `agent network capture --consent`: Packet Monitor's packet and drop counters, with no packet contents kept.

**Phase 2: transaction engine** (in progress, [how it works](docs/pack-authoring.md#how-the-engine-runs-an-action))

- `agent plan`, `agent run`, `agent undo`, `agent journal`: actions run as transactions (preconditions, capture, apply, verify, dead-man's switch, commit), and roll back on failure, with the rollback itself verified.
- Pack scripts are checked against their declared commands before running, then run in PowerShell's ConstrainedLanguage mode.
- A journal entry for every change, written before the change, and a safety stop after any failed rollback.
- Packs:
  - **startup**: turn startup programs off and on, as Task Manager does.
  - **storage**: delete old temp files (Auto tier) and empty the Recycle Bin (Confirm tier); clear a developer package cache (npm, pip, NuGet, Gradle, Maven, Cargo, Go, Yarn, pnpm); run one of Windows' own Disk Cleanup categories such as Update Cleanup or Windows.old, reporting the space freed (Confirm tier); and turn on Storage Sense with undo.
  - **registry**: set or delete any value, with undo, and with protected keys refused.
  - **recovery**: install Windows File Recovery (winfr), and recover deleted files to a different drive (never onto the drive being recovered).

**Phase 3: system tuning** (done; the round trip passed in Windows Sandbox, and debloat's remove-and-restore still needs a full VM)

- Declarative registry tweaks: a manifest lists values; the core saves, writes, verifies and restores them, and refuses protected keys.
- Packs: **privacy** (9 tweaks: advertising ID, suggestions and promoted installs, web search, Recall, activity history and more), **gaming** (5: game recording, Game Mode, mouse acceleration, GPU scheduling), **explorer** (8: file extensions, classic context menu, taskbar and more).
- **services**: change a service's start type, with essential and security services refused by the core.
- **power**: hibernation on or off, and power plans.
- **debloat**: remove 23 known preinstalled Store apps for the current user, with offline undo from Windows' provisioned copy.
- The **file-recovery** playbook ([playbook](skill/windows/playbooks/file-recovery.md)): what to stop doing immediately, the quick places to check first, choosing a winfr mode and filters, and an honest read on what can't be recovered. The read-only `get_recovery_options` tool supports it.
- The **registry** playbook ([playbook](skill/windows/playbooks/registry.md)): how the registry works, a map of where settings live, how to edit safely, and troubleshooting.

**Phase 1: read-only insight** ([guide](docs/insight.md))

- Collectors for hardware, disk usage, startup items, boot performance, memory and CPU, installed apps, services, security status and hardware health.
- An MCP server (`agent-mcp.exe`) with nine read-only tools, and a Claude Code skill with playbooks for "explain my PC", "where did my disk space go", "what slows my boot" and more.
- `agent snapshot`: the same data as JSON from the command line.
- Privacy masking: user and computer names, profile paths and emails are masked; serial numbers, MAC addresses and Wi-Fi names are never collected.

**Phase 0: foundations**

- The .NET 10 solution: core library, Windows service host (stub), MCP server and CLI.
- The action-pack format and a validator that enforces the safety checklist: `agent pack validate`.
- The Never list: operations no pack may perform, checked in CI.
- An example pack to copy ([docs/examples/example](docs/examples/example)), with a harmless action and Pester tests for apply and rollback. It isn't installed.
- CI on a fresh Windows VM: build, unit tests, pack validation, pack tests.

## Skills

One Claude Code skill, **windows** ([SKILL.md](skill/windows/SKILL.md)), holds the rules for every topic and routes to a playbook per area. Claude reads a playbook only when the conversation needs it, so the skill costs every Claude Code session one short description (about 200 tokens) instead of 22 (about 2,500). Each playbook teaches one area of Windows: read-only checks run freely, and changes are proposed and approved, or go through a pack.

| Playbook | For |
| --- | --- |
| [insight](skill/windows/playbooks/insight.md) | Explaining the PC: specs, disk space, boot, memory, startup, security, health |
| [registry](skill/windows/playbooks/registry.md) | Where settings live and how to edit them reversibly |
| [file-recovery](skill/windows/playbooks/file-recovery.md) | Getting deleted files back, with winfr |
| [repair](skill/windows/playbooks/repair.md) | DISM, SFC and chkdsk in the right order |
| [power](skill/windows/playbooks/power.md) | powercfg: battery, sleep, wake sources, plans |
| [apps](skill/windows/playbooks/apps.md) | winget: install, upgrade, pin, export and import |
| [event-logs](skill/windows/playbooks/event-logs.md) | Which log and event ID answers which question; `query_event_log` reads any log (not Security) with repeats grouped |
| [bsod](skill/windows/playbooks/bsod.md) | Analyzing blue screens with WinDbg and kd |
| [robocopy](skill/windows/playbooks/robocopy.md) | Safe copies, backups and mirrors |
| [disks](skill/windows/playbooks/disks.md) | Disks, partitions, USB sticks, without wiping the wrong disk |
| [sysinternals](skill/windows/playbooks/sysinternals.md) | Autoruns, Process Explorer and Monitor, Handle, TCPView, Sigcheck |
| [group-policy](skill/windows/playbooks/group-policy.md) | Why settings are managed or keep reverting |
| [network](skill/windows/playbooks/network.md) | Network diagnosis layer by layer |
| [drivers](skill/windows/playbooks/drivers.md) | Problem devices, driver rollback with undo, backups |
| [peripherals](skill/windows/playbooks/peripherals.md) | Displays, audio devices and printers |
| [accounts](skill/windows/playbooks/accounts.md) | PIN and Windows Hello, Microsoft vs local account, admins, UAC, profiles |
| [sharing](skill/windows/playbooks/sharing.md) | Sharing between PCs, NAS access, Remote Desktop |
| [settings](skill/windows/playbooks/settings.md) | Update restarts and pausing, time zone and clock, keyboard layouts, Print Screen |
| [dev](skill/windows/playbooks/dev.md) | PATH and which tool copy runs, CUDA for PyTorch, long paths, Dev Drive |
| [wsl](skill/windows/playbooks/wsl.md) | WSL errors, .wslconfig, distro disks, VirtualBox and VMware beside Hyper-V |
| [bitlocker](skill/windows/playbooks/bitlocker.md) | Encryption status, recovery keys, BIOS updates |
| [sandbox](skill/windows/playbooks/sandbox.md) | Testing files and tweaks in a disposable Windows |

## Try it with Claude Code

```powershell
./skill/install.ps1
```

Then start a new Claude Code session and ask "explain my PC". See the [insight guide](docs/insight.md) for details, including what needs administrator rights.

For changes that need administrator rights, install the machine copy and the agent service, from an elevated prompt:

```powershell
./skill/install.ps1 -Machine -Service
```

It puts the CLI, packs and service in `%ProgramFiles%\Agent`. Claude Code then runs without administrator rights. `agent run` hands those changes to the service, which shows the plan in a Windows dialog on your desktop and makes the change only after you click Yes. Confirm-tier changes are approved in the same dialog ([how](docs/SAFETY.md#how-changes-run)).

Two things don't go through the service:
- **Standard (non-administrator) accounts.** The service refuses their admin changes, as UAC would without an administrator's password.
- **Four admin actions that work on your own account or apps.** These are `permissions.ownership.take`, `debloat.app.remove`, `storage.disk-cleanup.run` and `wsl.update`, and they still need an elevated terminal.

Without the service, admin changes need an elevated terminal and the machine copy. An elevated `agent.exe` refuses to run from, or load packs or a journal from, folders a normal account can change ([why](docs/SAFETY.md#elevated-runs)). Either way, the journal for these changes is in `%ProgramData%\Agent\journal`.

## Repository layout

```
src/
  Agent.Core/       insight collectors, pack format and validator, Never list; transaction engine (phase 2)
  Agent.Service/    elevated Windows service host
  Agent.Mcp/        MCP server with the read-only insight tools
  Agent.Cli/        command-line front end (agent.exe)
packs/              first-party action packs
skill/              Claude Code skill, playbooks and installer
tests/              unit tests
docs/               insight guide, safety policy, pack authoring guide
```

The tray app (`Agent.Tray`) shows the watcher's findings; see [the watcher guide](docs/watcher.md#tray-icon).

## Build and test

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download). Pack tests also need PowerShell 7 and Pester 5.

```powershell
dotnet build Agent.slnx
dotnet test Agent.slnx
dotnet run --project src/Agent.Cli -- pack validate packs
```

Pack tests (PowerShell 7):

```powershell
Install-Module Pester -MinimumVersion 5.5.0 -Scope CurrentUser
Invoke-Pester -Path packs
```

## Documentation

- [Read-only insight](docs/insight.md): the phase 1 tools, administrator rights, privacy, installing for Claude Code.
- [Repair and drivers](docs/repair-and-drivers.md): repair status, crash history, devices, and the repair and drivers packs.
- [Network](docs/network.md): the diagnosis ladder, the network tools and commands, the network pack, and packet capture with consent.
- [File sharing and Remote Desktop](docs/sharing.md): `get_sharing_status` and the sharing pack.
- [Developer setup](docs/dev.md): `get_dev_environment`, the dev pack, and why PATH edits use an engine cmdlet.
- [WSL and virtualization](docs/wsl.md): `get_wsl_status`, the wsl pack, and why packs can't run `wsl.exe` directly.
- [Displays, audio and printers](docs/peripherals.md): the peripheral tools, and the display, audio and printers packs.
- [Demand](docs/demand.md): what people ask most about Windows, and how it set the order of the phases.
- [Safety policy](docs/SAFETY.md): design principles, autonomy tiers, the Never list, the CI checklist.
- [Pack authoring guide](docs/pack-authoring.md): how to write an action pack.
- [Contributing](CONTRIBUTING.md) and [security reporting](SECURITY.md).

## Roadmap

| Phase | Name | What it ships |
| --- | --- | --- |
| 0 | Foundations | Repo, CI, pack format, safety policy |
| 1 | Read-only insight | Machine snapshot, read-only MCP tools, Claude Code skill |
| 2 | Transaction engine | Capture, verify, rollback, journal, undo; storage and startup packs |
| 3 | System tuning | Debloat, privacy, registry, services, power, gaming |
| 4 | Network | Diagnosis ladder, Wi-Fi, DNS and proxy fixes |
| 5 | Repair and drivers | SFC/DISM, Windows Update repair, BSOD analysis, drivers, devices |
| 6 | WSL, VMs and developer | WSL install and startup repair, the WSL pack, VirtualBox and VMware beside Hyper-V, CUDA, dev environment, Dev Drive |
| 7 | Sharing and access | File sharing between PCs, Remote Desktop, sign-in and accounts, administrator rights, ownership and permissions |
| 8 | Watcher | Event collectors, rules engine, tray app |
| 9 | Declarative state | Desired state, drift detection, migration |
| 10 | Community | Pack registry, signing |
| 11 | Fleet | Managing many PCs |

Phases 6 and 7 were chosen from what people ask most about Windows on Super User ([demand](docs/demand.md)). Small packs for single settings people often ask about ship beside whichever phase is in progress; the first are update restarts, the time zone and clock, keyboard layouts and the Print Screen key ([guide](docs/settings.md)).

## License

[Apache 2.0](LICENSE).
