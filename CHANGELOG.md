# Changelog

Nothing has been released yet. This is how the project was built, phase by phase, newest first.

## Unreleased

### Third review fixes

- Protected services may only be turned further on than they are now (Disabled, Manual, AutomaticDelayed, Automatic): moving DHCP or Wi-Fi from Automatic to Manual was allowed and is now refused. `services.start-type.set` is 1.2.0.
- `query_registry` broke two privacy promises: it read environment variables (API keys saved with `setx`) and Wi-Fi names in `DhcpNetworkHint`, a doubled backslash got past its refused keys, and value names like `DefaultPassword` weren't hidden. One shared never-collect policy now decides for both query tools: paths are normalized as the registry opens them, more keys are refused (environment variables, Bluetooth pairing, recent files and commands), and values named like secrets or holding tokens are hidden. Tests plant a fake Wi-Fi name, API key, password and token and check none comes back.
- `query_cim` refuses event queries. It returned the connected Wi-Fi network's name as `MSFT_NetConnectionProfile.Name`; that property is now hidden for that class (by each row's own class, so superclass queries don't get past it), and a `WHERE` on any hidden property is refused before the query runs, so it can't confirm a guessed network name or address.
- `query_cim` and `query_registry` returned this PC's Bluetooth radio address inside device IDs and key names: `SWD\RADIO\BLUETOOTH_<address>` in `Win32_PnPEntity`, `Win32_PnPSignedDriver`, `Win32_SystemDevices`, `Win32_DeviceBus` and `Enum\SWD\RADIO`, and a device container's GUID made from that address. Only whole values were checked. Addresses inside text are now replaced: Bluetooth addresses in device IDs (the radio's, and paired devices' `BTHLE\DEV_…`, `BTHENUM\…&0&…_C…`, `BTHLEDEVICE\…`), and this PC's own adapter addresses in any form, in the query tools' values, key names, value names and paths, and again in the JSON layer for every tool. `LinkLayerAddress` (`MSFT_NetNeighbor`, the router's address) is a hidden name. The Bluetooth radio's address is read from its device ID, not only from the Bluetooth network adapter that also carries it, so device container IDs stay hidden on a PC without that adapter. Names ending in `Mac` are hidden only when it's a word of its own (`LocalMac`, `SwitchMAC`), not inside one (`Hmac`). Found by sweeping every read-only tool's real output on a PC against its saved Wi-Fi profiles, Wi-Fi history and adapter addresses; the 33 focused tools were already clean.
- `query_event_log` returned Wi-Fi names: WLAN-AutoConfig and NetworkProfile events carry `SSID:` and `Profile Name:` lines. Those providers' messages are now rebuilt from the event data without the fields that name a network or a device, every message loses labelled Wi-Fi names, hardware addresses and token-like strings, and `contains` searches only that text. A test checks the real Wi-Fi log of the machine running it.
- `query_event_log` still returned Wi-Fi names and the adapter's address through `Microsoft-Windows-Dhcp-Client/Admin` (events 50065, 50066, 50067 and 50076): DHCP writes the network's name, the name in hex and the address `0x…` into the sentence, where no label or format rule finds them. Every message now loses the values of its data fields named like a Wi-Fi name, an address or a secret (`NetworkHintString`, `NetworkHint`, `HWAddress`, `NetworkName`, `BtAddress`…), and this PC's own adapter addresses in any form, also where a GUID or device ID ends in one (Kernel-PnP, DeviceSetupManager). An event whose data can't be read shows no message. The hidden names add `MacAddr`, `…Mac`, `HWAddress`, `BtAddr`, `ProfileName` and `NetworkName`, for the registry and CIM too. 802.1X sign-in events (WLAN and wired) no longer name the account (`Identity`, `User`, `Domain`). The real-machine test now reads the network and device logs, not only the Wi-Fi log, and would have caught this.
- The migrations for the skill's earlier names (`windows`, and the `windows-*` skills before the single skill) are gone: nothing with those names was released, `install.ps1` deleted the `windows-*` folders without checking whose they were, and the `windows` folder check could never pass since its marker file is newer than the rename. A finding pointed to the `windows-accounts` skill; it now points to the accounts playbook.
- `jumpbag setup --remove --service` refuses while a change is in its dead-man's switch window (that task needs the machine install), and no longer says the journal is kept "for undo": undoing its admin changes needs `setup --service` again. `install.ps1 -RemoveMachine` does the same.
- On a standard account, an elevated terminal runs as the administrator, so `setup --service` there installed the CLI and registered clients in the administrator's profile. It now sets up only the service and says to register clients from a normal terminal; without `--service`, an elevated setup as another account is refused.
- The MCP server's registered path is now `%LOCALAPPDATA%\JumpBag\mcp\current\jumpbag-mcp.exe`, a junction to the installed version (made directly with `FSCTL_SET_REPARSE_POINT`, not `cmd /c mklink`, which would read `%` or `&` in a user name as more than a path), so the Claude Code plugin's setting and the clients' registrations survive upgrades.
- The skill folder is `jumpbag` (was `windows`). Setup and `install.ps1` replace or remove a skill folder only when it holds the `.jumpbag-skill` marker file that ships in `skill/jumpbag`, so a skill of someone's own, even one that mentions JumpBag, is left alone.
- Setup keeps the first `.jumpbag-backup` of a client's config instead of overwriting it on every run.
- `pack roundtrip` and `scenario run` approve Confirm-tier changes and run any PowerShell, and an agent could unlock them on an everyday virtual machine (Windows 365, Dev Box) by setting `JUMPBAG_DISPOSABLE_VM=1` or the GitHub runner variables. They now need Windows Sandbox or an HKLM marker only an administrator can set (`HKLM\SOFTWARE\JumpBag\Testing`, now a protected key), and release builds run them only in Windows Sandbox (so `Invoke-RoundTrips.ps1 -Release <zip>` still checks the release programs before a tag; on 2026-11-26 the x64 release build passed 67, failed 0, with 3 not applicable and 31 skipped).
- The fixers' "put back" ran `undo --since <first fix>`, which also undid any other change made meanwhile. It now undoes exactly the run's own changes (`undo --since ... --only <ids>`), and the service's dialog and approval cover only those.
- Group undo: the rest of the service's approval is cleared when the group finishes or fails; a standard account whose group includes administrator changes is refused before anything is undone; an elevated terminal refuses a group that includes the person's own changes (they're in a journal it doesn't use) instead of skipping them.
- Startup findings report a program as missing only when Windows says it isn't there: access denied, or a 32-bit entry's System32 that is really SysWOW64, no longer count.
- Managed Windows Update is also detected from MDM: Intune writes its update rings under `HKLM\SOFTWARE\Microsoft\PolicyManager\current\device\Update`, not the Group Policy key. Written from the Update CSP's value names; not yet checked on an Intune-enrolled PC. Checked on the maintainer's unmanaged PC with updates paused in Settings: Settings writes the pause only to `WindowsUpdate\UX\Settings`, and neither the checkup nor a Windows Update repair plan reports the PC as managed.
- Checkup gives each check a thread of its own instead of the shared pool, which on a 2-4 core laptop would start some checks seconds late; a check still running from an earlier checkup is reported, not started again. On the maintainer's PC all checks now finish in about 6 seconds. Not yet run in a 2-CPU Sandbox.
- Messages that said `install.ps1 -Machine` now name `jumpbag setup --service`, since release users don't have that script. The workflows pin each action to a commit, and the release workflow reads the tag from an environment variable instead of pasting it into its scripts.

### Renamed to JumpBag

- The project, the command (`jumpbag.exe`), the MCP server (`jumpbag`), the service (`JumpBag`, formerly `AgentWatcher`) and the folders (`%LOCALAPPDATA%\JumpBag`, `%ProgramFiles%\JumpBag`, `%ProgramData%\JumpBag`) take the new name.
- `skill/install.ps1` briefly moved installs from before the rename over (the journal, driver backups and findings, with the journal's permissions kept). The repository was never published, so the only such install was the maintainer's PC; once it was migrated, that code was removed before the first release. An install from before the rename has to be moved by hand.

### Group undo

- `jumpbag undo --since <entry>`: that change and every later one, across this account's journal and the service's, newest first, after one approval; it lists them first (with the irreversible ones it leaves) and stops at the first failure, saying what was undone and what's left. With the service, one dialog covers the group: the service lists its own changes from its journal, the caller's appear as checked ids, and the approval holds only for those of its changes, once each, for that session, for 15 minutes.
- The fixers (`jumpbag network|repair|drivers fix`) offer to put back the changes a run made when the problem is still there.

### Long-tail query tools

- `query_registry` (and `jumpbag registry`): any key's values and subkeys, down to 3 levels, read-only. Refuses the SAM and SECURITY hives and the keys holding Wi-Fi names (also through WOW6432Node); binary values by size only; strings that look like hardware addresses hidden; capped at 150 keys and 100 values per key.
- `query_cim` (and `jumpbag cim`): one WQL SELECT in an allowlist of 11 namespaces, with row, column, text and 15-second caps. Properties that identify hardware or people or hold secrets are left out and listed; Win32_Environment isn't read.

### Checkup

- `get_checkup` and `jumpbag checkup`: the quick read-only checks at once, each with its own time limit under about 20 seconds, returning findings only. A fixed list of upstream causes comes first (a safety stop, a pending restart, a failing or nearly full system disk, an organisation managing the PC, memory nearly full), then the rest by severity read from each finding's wording, each with its tool and the actions it names; then what wasn't checked. About 3,200 tokens on the maintainer's PC, capped near 4,000.
- Through the checkup, all 20 broken-PC scenarios are found with their fix, and the planted fault ranks first among the new findings in 15 of 18.
- The skill and the server instructions start broad questions with it. The idea comes from wfdiag; no code or text was taken (its licence allows no derivatives).

### Broken-PC scenarios

- `tests/scenarios/scenarios.yaml`: 20 faults, each planted for real in Windows Sandbox and checked against the findings of the tool its question leads to (`jumpbag scenario run`, guarded like the round trips; `Invoke-RoundTrips.ps1 -Scenarios`). All 20 pass; the first run passed 14 and found the gaps below.
- Findings now name their fix for a `.wslconfig` typo (`wsl.config.set`) and a disabled print spooler (`services.start-type.set`), and a disabled Windows Audio service is a finding with its fix.
- Protected services may be turned back on (Automatic, AutomaticDelayed or Manual), never off, so a Windows Update service disabled by a "debloat" tool can be restored with `services.start-type.set`; the finding names Windows' own start type. Agreed as a change to the safety policy on 2026-11-26.

### Release packaging

- `build/Publish-Release.ps1` builds self-contained single-file zips for x64 and ARM64 with checksums; `.github/workflows/release.yml` builds, signs (once set up) and publishes them on a `v*` tag. The x64 zip passed every round trip in Windows Sandbox with no .NET installed (66 passed, 0 failed).
- `jumpbag setup <client>... [--service]` installs a release and registers the MCP server with Claude Code (plus the skill), Claude Desktop, Cursor, VS Code and Codex; `--remove` undoes it. It refuses to run inside a packaged app's terminal, and so does `skill/install.ps1`, which no longer starts processes through WMI to get out of one.
- A Claude Code plugin and marketplace at the repository root, and `build/New-WingetManifest.ps1` for the `Grecil.JumpBag` winget package.

### Smaller additions

- Manifests can list warn-only checks (`warnings:`), shown with the plan and in the approval dialog. Windows Update repairs warn on a PC whose updates are managed by policy, and DISM RestoreHealth says up front when the component repair policy will stop it.
- `get_startup_items` flags entries whose program no longer exists.
- The blue-screen and slow-boot playbooks hand deep analysis to Microsoft's WinDbg MCP and ETW MCP when they're connected.

### Hardening and diagnostics gaps (after phase 8)

- The JumpBag service runs admin changes after a Yes in a Windows dialog on the desktop, so the coding agent no longer needs to run elevated ([how](docs/SAFETY.md#how-changes-run)). Actions that must run as the user are marked `runs_as_user` and refused there.
- New read-only tools: `get_policies` (Group Policy and MDM), `get_camera`, `get_bluetooth`, `get_user_folders` (OneDrive folder backup), `get_kernel_memory` (pool leaks). Boot partitions and WinRE in `get_repair_status`, inactive displays in `get_displays`, app crash causes in `get_hardware_health`, ports, encrypted DNS and VPN in `diagnose_network`, Store apps in the startup and app lists, triage dump analysis in `get_crash_history`.
- `network.proxy.winhttp-reset`, and `jumpbag repair fix` and `jumpbag drivers fix`, which fix step by step without the model.
- Round trips: `jumpbag pack roundtrip` applies and undoes every action with a test case, only on a disposable virtual machine. In Windows Sandbox: 66 passed, 0 failed, 3 not applicable, 31 skipped with reasons. It found 4 pack bugs, now fixed.
- Collectors run programs through one helper with a real timeout.

### Phase 8: the watcher ([guide](docs/watcher.md))

- Watcher rules in each pack's `rules/` folder: events in a window, boots much slower than usual (explained by what slowed them and what changed since the boot before), and changes (drivers, services, apps, updates, Windows features). 14 rules, from unclean shutdowns and blue screens to disk and hardware errors.
- The `JumpBag` service (`skill/install.ps1 -Service`): event log subscriptions, no polling (0 ms of CPU in 9 idle minutes on the test PC); the watcher only writes findings.
- `get_watcher_findings`, `jumpbag findings` and `jumpbag watcher scan` (a read-only replay of the last 30 days through the rules).
- The tray icon (`skill/install.ps1 -Tray`): coloured by the worst new finding, a notification for each new one, and a findings window with "Copy for Claude".

### Phase 7: sharing and access ([guide](docs/sharing.md))

- `get_sharing_status` and `jumpbag sharing`: each network's firewall profile, the file sharing, discovery and Remote Desktop firewall rules, shares and mapped drives, SMB signing and guest settings (why a NAS stops working on Windows 11 24H2), SMB1, and Remote Desktop (edition, NLA, port, Credential Guard and saved passwords).
- **sharing** pack: set a network Private or Public, turn on discovery and file sharing for Private networks only, and turn Remote Desktop on (NLA kept, never open on Public networks) or off. SMB1 is never turned on.
- Accounts: `get_accounts` and the **accounts** pack (allow removing the PIN, give or take admin rights, never demoting the signed-in or last admin).
- Ownership and permissions: `get_permissions` explains "Access denied", and `permissions.ownership.take` makes you the owner of data from another PC or an old drive, with every item's owner and permissions saved for an exact undo.

### Everyday settings ([guide](docs/settings.md))

- `get_everyday_settings` and `jumpbag settings`: Windows Update active hours, restart reminders, pauses and policies; the time zone and automatic time; the Print Screen key; languages and keyboards.
- **updates**, **time** and **keyboard** packs.

### Phase 6: WSL, VMs and developer ([guide](docs/wsl.md))

- `get_wsl_status` and `jumpbag wsl [--error <text>]`, without starting WSL: firmware virtualization, the hypervisor and what keeps it on, the features WSL needs, each distro, `.wslconfig` mistakes WSL ignores silently, Docker's data disk, and VirtualBox, VMware and Android emulators that clash with Hyper-V.
- **wsl** pack. Packs reach `wsl.exe` only through a cmdlet that runs fixed management operations, never Linux commands.
- Developer setup ([guide](docs/dev.md)): `get_dev_environment` (PATH, which copy of each tool runs, package managers, CUDA, long paths, Developer Mode, Dev Drives) and the **dev** pack.

### Phase 5: repair and drivers ([guide](docs/repair-and-drivers.md))

- `get_repair_status`, `get_crash_history`, `get_devices`.
- **repair** pack (DISM RestoreHealth, SFC, Windows Update cache reset) and **drivers** pack (back up all drivers, roll a device back with undo; network and graphics rollbacks have a dead-man's switch).
- Displays, audio and printers ([guide](docs/peripherals.md)): `get_displays`, `get_audio_devices`, `get_printers`, and the display, audio and printers packs.

### Phase 4: network ([guide](docs/network.md))

- A diagnosis ladder in plain code: adapter, Wi-Fi link, IP address, router, DNS, internet, then proxy, VPN and firewall. Four planted faults were found and fixed in Windows Sandbox.
- `diagnose_network`, `get_wifi_details`, `get_network_connections`, `benchmark_network`, and the **network** pack with a dead-man's switch on changes that could cut the connection.
- `jumpbag network fix`, which diagnoses and fixes without the model, asking before each change; `jumpbag network capture --consent` for Packet Monitor's counters, with no packet contents kept.

### Phase 3: system tuning

- Declarative registry tweaks: a manifest lists values; the core saves, writes, verifies and restores them, and refuses protected keys.
- **privacy**, **gaming**, **explorer**, **services**, **power** and **debloat** packs.
- The **file-recovery** and **registry** playbooks, and `get_recovery_options`.

### Phase 2: transaction engine ([how it works](docs/pack-authoring.md#how-the-engine-runs-an-action))

- `jumpbag plan`, `jumpbag run`, `jumpbag undo`, `jumpbag journal`: actions run as transactions and roll back on failure, with the rollback itself verified.
- Pack scripts checked against their declared commands, then run in ConstrainedLanguage mode.
- A journal entry before every change, and a safety stop after any failed rollback.
- **startup**, **storage**, **registry** and **recovery** packs.

### Phase 1: read-only insight ([guide](docs/insight.md))

- Collectors for hardware, disk usage, startup items, boot performance, memory and CPU, installed apps, services, security status and hardware health.
- The MCP server (`jumpbag-mcp.exe`), with nine read-only tools at the time, and a Claude Code skill with playbooks.
- `jumpbag snapshot`, and privacy masking: user and computer names, profile paths and emails are masked; serial numbers, MAC addresses and Wi-Fi names are never collected.

### Phase 0: foundations

- The .NET 10 solution, the action-pack format and validator (`jumpbag pack validate`), the Never list, an example pack, and CI on a fresh Windows VM.
