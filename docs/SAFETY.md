# Safety policy

This policy overrides convenience. A pull request that breaks a rule needs an explicit exception in its description and maintainer approval.

## Design principles

1. **Reversible by construction.** Every action ships with a rollback. Irreversible actions must say so, and are limited to regenerable data (caches, temp files) or forced into the Confirm tier.
2. **Typed actions, never a raw admin shell.** Changes are declared actions run by the transaction engine, which enforces the tiers, the Never list and the protected keys and services. The model calls them through `jumpbag.exe` from a normal terminal; changes that need administrator rights run behind the JumpBag service, and approvals come from a dialog at the desktop, not from the model's terminal (see "How changes run" below).
3. **Code where possible, model where useful.** Collection, rules, verification and rollback are deterministic code. The model plans, chooses actions and explains.
4. **Rollback works offline.** A change that breaks networking is undone locally, without the model.
5. **Verify, don't assume.** Every action declares checks that run after it. A failed check triggers rollback.
6. **Everything is visible.** Each change is journaled with what changed, why, who asked, and how to undo it.
7. **Official sources only.** Apps from winget, the Microsoft Store or the vendor. Drivers from Windows Update or the hardware vendor.
8. **Conservative by default.** New installs start at the most cautious setting. Users raise it themselves.

## Autonomy tiers

| Tier | Behavior | Examples |
| --- | --- | --- |
| `auto` | Runs and logs | Scans, temp and cache cleanup, DNS flush |
| `auto-undo` | Saves the undo first, runs, reports afterwards | Removing bloat apps, startup items, safe registry tweaks |
| `confirm` | Shows the plan and waits for the user's approval | Drivers, services, network stack reset, firewall rules |
| Never | Refused, whatever the settings | See the Never list below |

Packs declare `auto`, `auto-undo` or `confirm`. They cannot declare Never; the Never list lives in the core. Users can make tiers stricter but never loosen the Never list.

Approvals for `confirm` actions come only from the user through the interface. Text the model reads from web pages, files or logs can never approve an action.

## The Never list

Defined in [`src/JumpBag.Core/Safety/NeverList.cs`](../src/JumpBag.Core/Safety/NeverList.cs). In phase 0, CI scans every pack script for these operations. From phase 2 the engine also blocks them at run time.

| Rule | Refuses |
| --- | --- |
| `boot-config` | Editing boot configuration with `bcdedit` (reading with `bcdedit /enum` is allowed) |
| `defender-disable` | Turning off Microsoft Defender protection |
| `tamper-protection` | Changing Tamper Protection |
| `uac-disable` | Changing User Account Control (`EnableLUA`) |
| `firewall-disable` | Turning off Windows Firewall |
| `system-files-delete` | Deleting, moving, renaming or overwriting files in `System32` or `SysWOW64` |
| `remote-code` | Running code from strings or downloads (`Invoke-Expression`, `DownloadString`) |
| `execution-policy` | Weakening the PowerShell execution policy |

Changing the Never list needs a maintainer vote.

## Protected registry keys

Defined in [`src/JumpBag.Core/Safety/ProtectedRegistry.cs`](../src/JumpBag.Core/Safety/ProtectedRegistry.cs). The `registry_write_allowed` precondition refuses these before anything is captured or changed. It is the Never list in registry form, plus the places malware uses to persist or escalate:

| Rule | Protects |
| --- | --- |
| `security-hives`, `lsa`, `security-providers` | Accounts, secrets, sign-in and credential protection |
| `boot-config`, `secure-boot`, `boot-execute` | Boot configuration, Secure Boot, programs run before Windows starts |
| `device-guard` | VBS and Memory Integrity (they get their own Confirm action with a warning) |
| `firewall`, `defender`, `security-services` | Firewall policy, Defender and Tamper Protection, security services |
| `uac` | User Account Control values |
| `winlogon`, `ifeo`, `appinit` | Winlogon shell, Image File Execution Options, AppInit_DLLs |
| `software-restriction` | Software restriction and AppLocker policies |
| `uac-bypass`, `environment-hijack` | Per-user file handlers used for UAC bypasses, and the Windows folder variables |
| `jumpbag` | JumpBag's own machine settings under `HKLM\SOFTWARE\JumpBag`, such as the disposable-machine marker that lets round trips run |

Only HKCU and HKLM can be written; other hives are refused. Changing this list needs a maintainer vote.

**Sanctioned exceptions.** A few protected settings are legitimate trade-offs that people choose on purpose. For those, `ProtectedRegistry.SanctionedExceptions` names the exact action IDs allowed past one rule. Each must be a dedicated, Confirm-tier action whose description explains the trade-off. The only entry today is `device-guard`, for `compatibility.memory-integrity.disable` and `compatibility.memory-integrity.enable`. The generic registry pack is never on this list. Adding an entry needs a maintainer vote.

Pack scripts are inspected for this too: a literal protected registry path in a script is refused before it runs, and a script that writes the registry at a path computed at run time (values at any computed path, keys at a computed path that starts with a registry drive) must declare a `registry_write_allowed` precondition.

## How changes run

- The MCP server only reads. Changes run through `jumpbag.exe`, which the model calls from a normal (not elevated) terminal. The engine checks tiers, the Never list, protected keys and services, and pack rules on every run.
- **Changes that need administrator rights go through the JumpBag service** (`install.ps1 -Machine -Service`, LocalSystem). `jumpbag.exe` sends the request over the `JumpBagActions` named pipe. The service:
  - takes requests only from an administrator's account in a signed-in session;
  - has the machine install's `jumpbag.exe` plan the change, and stops there if it can't run;
  - shows the plan in a Windows dialog on the caller's desktop: No is the default button, and no answer within 2 minutes means No;
  - on Yes, runs the machine install's `jumpbag.exe` as SYSTEM, with every rule of an elevated run (trusted locations, the machine journal, the dead-man backstop).
- **Every change through the service is asked about**, whatever its tier, because a program running as an administrator without elevation could otherwise use the service to skip UAC. Undo, keeping an interrupted change and clearing the safety stop are asked about too.
- **Confirm-tier changes `jumpbag.exe` runs as the signed-in person** are also approved in the service's dialog, and `--yes` counts for nothing once the service is installed. If the service doesn't answer (stopped, or busy with another change), the change is refused rather than falling back to `--yes`, so tying up the pipe can't move approval back to the model's terminal. Such a change uses only that person's own rights, which the model's terminal already holds, so this keeps the person in the loop rather than adding a barrier. Any account may ask for this dialog, so it never shows the caller's words: a run's plan comes from the machine install's `jumpbag.exe`, and an undo is described from its checked entry and action ids.
- **The dialog is drawn by Windows itself** (`WTSSendMessage`), as SYSTEM, so programs running as the user can't press its buttons.
- **Squatting is checked.** `jumpbag.exe` only talks to a pipe served from session 0, so a program the user runs can't pose as the service. The service runs only an `jumpbag.exe` whose folder administrators alone can change, and passes the model's values only as `name=value` arguments, never as options.
- **The pipe can't be held open.** A caller has 3 seconds to send its request, one change runs at a time, and a change still running after 2 hours is stopped and left in the journal as interrupted.
- **What doesn't go through the service:**
  - *Standard (non-administrator) accounts.* The service refuses their admin changes, as UAC would without an administrator's password; such a person needs an administrator. They can still run changes within their own rights, and their Confirm-tier changes are approved in the dialog.
  - *Actions that work on the signed-in person's own profile, apps or WSL* (`permissions.ownership.take`, `debloat.app.remove`, `storage.disk-cleanup.run`, `wsl.update`). The service runs as SYSTEM and can't act as that person, so these declare `runs_as_user: true` and run only from that person's elevated terminal.
- **Undoing a group of changes** (`jumpbag undo --since <entry>`) undoes that change and every later one in this account's journal and the service's, newest first, and stops at the first that fails (a failed rollback sets the safety stop as always). It lists them first, including the irreversible ones it leaves. With the service installed there is one dialog for the group: the service lists its own changes by running its `jumpbag.exe` against its own journal, and the caller's changes appear only as checked entry and action ids. On Yes, the service undoes the changes of its own that the dialog listed, each once, for that session, within 15 minutes, without asking again; anything else asks as usual. When the group finishes or stops at a failure, the CLI clears what is left of that approval. A standard account whose group includes administrator changes is refused before anything is undone, by the CLI and by the service, rather than undoing its own and then being refused the rest; an elevated terminal refuses a group that includes the person's own changes, which are in a journal it doesn't use. `--only <ids>` narrows the group to exactly those changes: the fixers use it to put back their own run's fixes and nothing else made meanwhile, and the dialog lists only those.
- **The fixers that work without the model** (`jumpbag network fix`, `jumpbag repair fix`, `jumpbag drivers fix`) ask in the terminal, then run each fix exactly as `jumpbag run` does. With the service installed, a "yes" typed (or piped) into them doesn't approve a Confirm-tier or administrator change by itself: the service's dialog still does.
- **Without the service**, Confirm-tier actions need `--yes`, which the model's instructions say to pass only after the user agrees in chat. Nothing outside the model checks that, and admin changes then need Claude Code itself to run elevated.
- Restore points are a best-effort extra, not the safety net: Windows creates at most one a day and only with System Protection on. Per-action capture is what undo relies on, and a skipped restore point is noted in the journal.
- The dead-man's switch survives `jumpbag.exe` dying during its window: for elevated runs from the machine install, a one-off SYSTEM task settles the change (checks again, keeps or reverts) a minute after the window and after a restart. It's never registered for a copy a normal account could change. Display changes confirmed by a person aren't backed this way.

## Elevated runs

Anything a normal account can change can be changed by any program that account runs. If an elevated run used such a file, that program would get administrator rights through it. So when `jumpbag.exe` runs elevated:

- **It runs only from, and reads only from, locations administrators alone can change.** That covers the program itself (`%ProgramFiles%\JumpBag\cli`), the packs whose scripts it runs (`%ProgramFiles%\JumpBag\packs`) and the journal whose saved state undo writes back (`%ProgramData%\JumpBag\journal`, created admin-only). Every file and folder in them is checked for its owner and for write rights held by anyone other than SYSTEM, Administrators and TrustedInstaller, and the folders above them for rights to replace them. `install.ps1 -Machine` puts the CLI and packs there. The copy in `%LOCALAPPDATA%` refuses to run elevated. `JUMPBAG_PACKS` and `JUMPBAG_JOURNAL` are ignored, because environment variables live in the user's own registry hive. `--allow-untrusted` overrides this, for developing packs only.
- **Pack scripts never auto-load modules.** `PSModulePath` includes folders the user can write (Documents), so a planted module could answer to a command name. Packs use built-in cmdlets, the engine's own cmdlets, and Windows modules imported from System32 by full path (DnsClient, NetSecurity, NetAdapter, NetConnection, NetTCPIP, PrintManagement, International, CimCmdlets, Appx).
- **Undo treats the journal as data.** Registry restores apply the protected-key list, a declarative tweak restores only the values its manifest writes, and the action's `registry_write_allowed` and `service_change_allowed` guards run again on the saved parameters. A tampered entry is refused before anything is written.

The JumpBag service follows the same rule: it runs as LocalSystem from `%ProgramFiles%\JumpBag\service`, starts only the machine install's `jumpbag.exe`, and its findings folder is writable only by SYSTEM and administrators.

## Protected services

Defined in [`src/JumpBag.Core/Safety/ProtectedServices.cs`](../src/JumpBag.Core/Safety/ProtectedServices.cs). The `service_change_allowed` precondition refuses to reconfigure services that Windows needs to boot and sign in (RPC, DCOM, session and profile services, WMI, Task Scheduler), that keep it updated and able to install software (Windows Update and its helpers, BITS, Windows Installer, Store app services, cryptographic services, activation), that keep it secure (Defender, Security Center, firewall, Base Filtering Engine), that provide basic networking (DHCP, DNS client, network list, Wi-Fi), and `Appinfo`, without which "Run as administrator" stops working. The one change allowed is turning a protected service further on than it is now, in the order Disabled, Manual, AutomaticDelayed, Automatic: "debloat" tools often disable Windows Update, and restoring it only gives back what Windows needs. Moving one down (DHCP from Automatic to Manual would leave the PC without a network at the next boot), turning one off, or changing it with no start type given, is refused. Undo restores the state saved before, as for any action. Changing this list, or this rule, needs a maintainer vote; the rule was agreed on 2026-11-26.

## Never collected

Defined in [`src/JumpBag.Core/Safety/NeverCollect.cs`](../src/JumpBag.Core/Safety/NeverCollect.cs), one policy for every reader that can be pointed anywhere (`query_registry`, `query_cim`, `query_event_log`). Registry paths are normalized the way the registry opens them before they are checked (doubled backslashes, spaces around segments, the 32-bit view, numbered control sets, `HKU\<account>` for `HKCU`), and the normalized path is what gets opened. Refused keys: the SAM and SECURITY hives, environment variables (user, machine and volatile), Wi-Fi network lists and profiles, Bluetooth pairing, and Explorer's lists of recent files, searches and commands. Hidden values and properties: names that say password, secret, token, credential, API or access key, connection string, serial, hardware, Bluetooth or link-layer address, SSID, Wi-Fi profile or network name, or network hint; text that is a hardware address or a well-known token format. `query_cim` also hides properties that hold such a value under an ordinary name in one class (`Name` of `MSFT_NetConnectionProfile`, the connected network's name), checked against each row's own class so a superclass query doesn't get past it, and skips rows of refused classes reached through a superclass. It refuses a `WHERE` clause on any hidden property before running, including the class-only ones when the query's class is that class or an ancestor, since a row coming back would confirm a guess. Addresses inside longer text are replaced too: Bluetooth addresses in device IDs (the radio's `SWD\RADIO\BLUETOOTH_…`, `BTHLE\DEV_…`, `BTHENUM\…&0&…_C…`, `BTHLEDEVICE\…_…`) and this PC's own addresses in any form (every network adapter's, and every Bluetooth radio's, read from its device ID so it's known even without a Bluetooth network adapter), also where a GUID was made from one (device containers). `query_registry` and `query_cim` do this for every value, key name, value name and path, and the JSON layer does it again for everything every tool returns. Not covered there: a `WHERE` filter on a property whose value is hidden only by what it contains, such as `DeviceID LIKE '…'`, can still test a guessed address, one query per guess, and so can asking `query_registry` for a guessed full path such as `Enum\SWD\RADIO\BLUETOOTH_<guess>`, which says whether the key exists. A 48-bit address is impractical to guess blind. Event messages: events from the Wi-Fi, network-profile and network sign-in providers (WLAN-AutoConfig, Wired-AutoConfig, OneX, NetworkProfile, NlaSvc, WiFiNetworkManager) are never formatted; their message is rebuilt from the event data without the fields that name a network, a device or the account an 802.1X sign-in used (SSID, profile name, network name and description, MAC addresses, identity, user, domain). Every other message loses the values of its data fields named like the hidden values above wherever they appear in the text: DHCP writes the Wi-Fi name, the name in hex and the adapter's address into its sentences, and Group Policy writes the network's name. Then labelled lines such as `SSID:` are emptied, and hardware addresses written with separators, this PC's own adapter addresses in any form (also at the end of a GUID or device ID), and token-like strings are replaced. When an event's data can't be read, its message isn't shown. The `contains` filter searches only that text, so it can't be used to guess a hidden name. Not covered: a Wi-Fi name, or another device's address, that a provider writes into its text without a data field naming it. Tests plant fake names, addresses, accounts and tokens in Wi-Fi, DHCP and other events; another reads the real Wi-Fi, DHCP, network profile, NCSI, Wcmsvc, Group Policy, System, Kernel-PnP and DeviceSetupManager logs of the machine running the tests and checks that none of the Wi-Fi names and addresses their events hold comes back. Changing this policy needs a maintainer vote, like the rules above.

## The CI checklist

`jumpbag pack validate` enforces these rules on every pack. A pack that fails cannot merge.

- `pack.yaml` has a lowercase name matching its folder, a semantic version, a title, at least one maintainer and a minimum Windows build.
- Each action's id starts with the pack name and matches its file name.
- Each action declares its tier, elevation need, reboot need, the areas it touches, and the commands its scripts may run.
- Reversible actions declare `capture` and `rollback`. Irreversible actions set `irreversible: true` with a reason, and cannot use `auto-undo`. At the `auto` tier they may only touch regenerable data (`files` or `caches`, such as temp files or the DNS cache).
- Every action has at least one `verify` check.
- Actions touching network, boot, display or input have a `deadman` block, so the engine can revert them without pack code or the model. Its check is one of `internet_reachable`, `gateway_reachable` or `dns_answers`: built in, and taking no arguments, because the switch passes none (a check that needs arguments would always fail and revert every change).
- Every script reference (`name.ps1#Function`) points at a script and function that exist.
- Every reversible action is run for real, then undone (or skipped with a stated reason, such as needing real hardware), on a disposable virtual machine (`jumpbag pack roundtrip`, run in Windows Sandbox; 67 passed and 0 failed on 2026-11-26, with the release build): it must commit, and its undo must restore exactly the captured state. Actions that need parameters have a case in `tests/roundtrip.yaml`, or a skip with the reason. Packs with scripts also have Pester tests for their helpers. CI has a round-trip job for GitHub-hosted runners, but it hasn't run yet: the repository hasn't been pushed.
- No script uses an operation on the Never list.

## Review rules

- Packs with only `auto` and `auto-undo` actions need one maintainer approval.
- Any `confirm` action needs two maintainer approvals.
- Changes to the policy engine, the Never list or this document need a maintainer vote.
- Packs are signed at release (phase 10). Unsigned third-party packs run at the `confirm` tier until a user promotes them.

## Reporting a safety problem

If an action can do harm the checklist misses, report it privately as described in [SECURITY.md](../SECURITY.md).
