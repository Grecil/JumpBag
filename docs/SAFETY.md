# Safety

JumpBag is for people who run their own PC and would rather be warned than refused. The agent gets what you have: every log, every key, full output, and administrator rights when you start it elevated. Safety comes from nets that catch a mistake, not fences that stop the work.

## The rules

1. **Everything is journaled.** Every action records what it changed, why, who asked, and how to undo it. `jumpbag journal` lists them.
2. **Undo is one command away.** Each action saves what it will change before changing it, and `jumpbag undo <entry>` puts it back. `jumpbag undo --since <entry>` puts back that change and every later one.
3. **Hazards are warned about and confirmed, never refused.** A change that can stop Windows starting, take away a protection, lock out sign-in, break Windows' own files or wipe a disk is a hazard. The plan names it, with what can go wrong and the way back, and it needs the person's yes (`--yes`) before it runs. The agent treats the same changes made with its own shell the same way.
4. **Nets that work without the agent.** A change that can cut the network or the display has a dead-man's switch: if the PC stops answering, it's reverted on its own, even if the agent dies.
5. **Verify, then commit.** Every action checks its result. A failed check rolls the change back, and the rollback is checked too. A failed rollback sets a safety stop: no further changes until `jumpbag safety-stop clear`.
6. **No telemetry.** JumpBag reports nothing to anyone, and turns off the usage reports the PowerShell engine inside it would send Microsoft. Only the network tools send anything, and that's [test traffic](network.md). What the tools read goes only to the model client you run. `jumpbag snapshot --redact` masks names and addresses when you want to post output in public; what the agent reads is never masked.

## Hazards

Defined in [`src/JumpBag.Core/Safety/Hazards.cs`](../src/JumpBag.Core/Safety/Hazards.cs). The engine finds them in an action's declarative registry writes, in the paths, services and files its `registry_write_allowed`, `service_change_allowed`, `path_change_allowed` and `delete_allowed` preconditions name, in the paths `jumpbag exec` deletes (`Remove-Item`, `del`, `rd` and their aliases), and in its apply script's parsed commands (aliases resolved, split lines joined, splatted parameters expanded).

| Kind | What | Can go wrong | Way back |
| --- | --- | --- | --- |
| `boot` | Editing the boot configuration directly (bcdedit, the BCD hive), Secure Boot state, programs that run before Windows starts | Windows doesn't start; BitLocker asks for its recovery key | Undo; Startup Repair or Safe Mode from Windows RE; keep the recovery key at hand |
| `boot-trial` | A boot pack action's change to the boot entry (hypervisor, test signing), tried once: it goes on a copy that boots one time while the old entry stays the default, with BitLocker suspended for that restart | Windows doesn't start with it | Restart: the old entry starts, unchanged, and the change is dropped. Undo before the restart cancels it |
| `security` | Turning off Defender, Tamper Protection, the firewall or UAC; Defender exclusions; VBS and Memory Integrity; security services; software restriction and AppLocker policies | The PC is exposed until it's turned back on | Undo turns it back on |
| `sign-in` | The SAM and SECURITY hives, LSA, security providers, Winlogon's shell, Image File Execution Options, AppInit_DLLs, per-user handlers for programs and Settings, the Windows folder variables | Signing in, or starting programs, fails | Undo; Safe Mode, or Windows RE's command prompt with `reg load` |
| `core-service` | Turning down or off a service Windows needs to boot, sign in, update, stay secure or reach the network, through `services.start-type.set` or its registry key (turning one back on isn't a hazard) | Windows loses what it provides at the next start | Undo restores the start type while Windows still starts and signs in; if it doesn't, Windows RE and `reg load` of the SYSTEM hive to set `Start` back |
| `driver` | Turning down a driver Windows loads while it starts (Start 0 or 1), the filter drivers of a device class (`UpperFilters`, `LowerFilters`), removing a driver from the driver store | The device stops working; for a storage, boot or system driver, Windows doesn't start | Undo while Windows starts; `drivers.backup` to reinstall; Windows RE and `reg load` otherwise |
| `disk` | `Format-Volume`, `Clear-Disk`, `Remove-Partition`, `diskpart`, `format` | Everything on it is gone | None once it runs: check the disk and keep a backup |
| `system-files` | Deleting, moving or overwriting files in System32 or SysWOW64; deleting anything of Windows' own (the Windows folder, System Volume Information, Recovery, `pagefile.sys` ...) or a whole drive; the owner and permissions of Windows, Program Files, ProgramData, System Volume Information or the Recycle Bin | Windows itself breaks | `sfc /scannow` and DISM `/RestoreHealth` (the repair actions); Disk Cleanup (`storage.disk-cleanup.run`) is the supported way to free space there; undo for permissions |
| `protected-key` | Taking ownership of a registry key Windows protects (`registry.key-ownership.take`): Administrators become its owner with full control of that one key | Windows Update or a repair can't update the key; admin software can change it | Undo puts the saved owner and permissions back exactly, TrustedInstaller included |
| `personal-data` | Deleting your files: anything in your profile or on a drive that isn't recognized as a cache, rebuildable or an app's, and a git repository's history | Documents, photos, saves or projects are lost | From the Recycle Bin (`storage.files.recycle`), undo; deleted for good, only a backup or file recovery |
| `app-data` | Deleting an app's program or data (Program Files, ProgramData, AppData, Store packages), including data no installed app matches, which only you know is unused | The app loses its settings, sign-ins or data, or stops working | From the Recycle Bin, undo; to remove an app, uninstall it instead |
| `other-account` | The owner and permissions of another account's profile, and deleting its files | That account loses access to its files, or loses them | Undo puts every item's owner and permissions back; deleted files come back from the Recycle Bin with undo |
| `test-marker` | JumpBag's disposable-machine marker (`HKLM\SOFTWARE\JumpBag\Testing`) | Round trips and scenarios will make real changes on this PC | Undo removes it |

Anything not on this list runs at its tier.

## Tiers

| Tier | Behavior |
| --- | --- |
| `auto` | Runs and logs. Only for regenerable data, such as temp files and the DNS cache. |
| `auto-undo` | Saves the undo first, runs, reports afterwards. |
| `confirm` | Runs after the person's yes (`--yes`), with a restore point when Windows allows one. |

A hazard needs the yes whatever the tier, and gets the restore point too.

## How changes run

- Read-only tools run as you. Wherever the process has the rights, they read: an elevated client reads the Security log and HKLM keys a normal account can't; the SAM and SECURITY hives open only as SYSTEM.
- Changes run through `jumpbag.exe`, from the same terminal the agent uses. Administrator rights come one of two ways, and neither has a per-change dialog:
  - **A session:** `jumpbag session start` shows one UAC prompt and starts an elevated broker for up to 12 hours (2 by default). `jumpbag exec` runs commands through it, and `jumpbag run`, `undo`, `plan`, `checkpoint`, `capture`, `diff` and `rollback` go through it from an unelevated terminal. Commands inherit the broker's administrator rights; it borrows no other account's token. Its pipe opens only for your account and never from the network, and it runs commands only for the agent that started it and that agent's children (status and end from any of your programs, as the tray). For apps made of several processes of the same name (Claude Desktop, VS Code, Cursor) the agent is the app's main process, so its MCP server and its terminals share the session; from a terminal opened by hand, it's that window's shell. JumpBag's own read-only commands (`events`, `registry`, `snapshot`, `devices` and the like) also go through the session, and run even during a safety stop, when looking is the point. The session ends when its time is up, on `jumpbag session end` or from the tray, or when the agent exits, and a command still running is let finish. It takes a checkpoint first. exec refuses hazards without `--yes`, and runs nothing while a safety stop or an interrupted change is active. Every command is journaled; `jumpbag undo` doesn't undo one, `jumpbag rollback` against a checkpoint does. A command cut short (Ctrl+C) blocks nothing.
  - **An elevated client:** start your agent (Claude Code, Cursor, a terminal) with Run as administrator.
- The agent may also change things with its own shell. JumpBag's actions are the fast, verified, undoable path; undo covers only them. When none fits, the agent takes a checkpoint first (`jumpbag checkpoint`, or `jumpbag capture` for one item), treats hazards the same way, and shows `jumpbag diff` afterwards; `jumpbag rollback` puts it back. See [time-machine.md](time-machine.md) for what a checkpoint covers.
- **One check holds against a hijacked agent: your client's permission prompt.** JumpBag's hazard approval is the agent passing `--yes` after asking you, so JumpBag can't tell your yes from the agent's own. Don't auto-approve `jumpbag exec`, `jumpbag run` or `jumpbag rollback`, nor `jumpbag safety-stop clear` and `jumpbag journal resolve`, which lift the stops below.
- A safety stop or an interrupted change blocks every change, approved or not, until you clear it (`jumpbag safety-stop clear`, or `jumpbag undo` / `jumpbag journal resolve` for the interrupted one). The agent never clears one itself. Undoing an administrator change needs an elevated terminal, and is refused up front without one.
- An elevated run refuses to use a program, packs or journal that another account on the PC could change (a specific other account, or a group such as Users when someone else can sign in), since that account would get administrator rights, and SYSTEM through the dead-man's switch task. You, Administrators, SYSTEM, TrustedInstaller and app containers running as you are trusted.
- Pack scripts are ordinary PowerShell in full language mode: any command, .NET, modules. A pack's `commands` list documents what it runs; it doesn't limit it.
- Recipes ([recipes.md](recipes.md)) run their steps the same way: actions as transactions, commands and scripts as `exec` runs them. There's no signing: `jumpbag recipe show` prints every step, command, check and file before anything runs, and runs nothing from the recipe. `drift` and `apply` run the recipe's checks to tell what's in place, except a check with a hazard, which runs only with `apply --yes`. A git recipe is fetched only by `show`, which runs as you, never through a session; `drift` and `apply` use the commit `show` read. Elevated, `drift` and `apply` refuse a recipe folder another account could change before any check runs. `apply --yes` takes a checkpoint first.
- The dead-man's switch: during a change's window the engine checks a built-in condition (`internet_reachable`, `gateway_reachable` or `dns_answers`). For actions with `elevation: required` run elevated, a one-off SYSTEM task settles the change if `jumpbag.exe` dies during the window.
- Restore points are a best-effort extra, not the net: Windows makes at most one a day, and only with System Protection on. Per-action capture is what undo relies on.

## Accepted risks

These are known and chosen. They are not bugs, and a review that finds them shouldn't reopen them.

1. **A hijacked agent can do anything you can.** Prompt injection from a web page, a log or a repository can steer an agent, and in an elevated client it has administrator rights. A session gives it the same, for the agent that opened it. The check is your client's permission prompt on each command, `jumpbag exec` and `jumpbag run ... --yes` included. Running with every command auto-approved is your call.
2. **Everything the tools return goes to your model provider**: Wi-Fi names and access point addresses, yours and nearby networks', hardware addresses, user names, email addresses, and secrets stored in environment variables or the registry.
3. **Undo can't undo** data that left the PC, firmware changes, deleted data without a copy, or a wiped disk. An item `storage.files.recycle` sent to the Recycle Bin comes back only while it's still there: once the bin is emptied (or Windows trims it to its size limit), undo fails and sets a safety stop, as any undo that can't restore does.
4. **"Leftover" app data is a guess.** The drill-down marks app data no installed app matches, untouched for 90 days, as probably left by an uninstalled app; a portable app or a tool without an uninstaller looks the same. Deleting it is an `app-data` hazard either way, approved one item at a time.
5. **Packs, scripts and recipes from other people run with full power.** Read them first: `jumpbag recipe show` prints everything a recipe runs, including the checks `drift` runs.
6. **Malware already running as you can ride along**, for example by changing packs, the journal or JumpBag itself in your own folders, which an elevated run, a session and the dead-man's switch task as SYSTEM then use; or by starting itself under the agent that has a session open (the session checks which program a command comes from, but a program running as you can arrange to be that program's child). Another account can't: an elevated run refuses files another account could change. UAC isn't a security boundary, and JumpBag doesn't try to be one.

## The pack checklist

`jumpbag pack validate` checks every pack. A pack that fails can't merge.

- `pack.yaml` has a lowercase name matching its folder, a semantic version, a title, at least one maintainer and a minimum Windows build.
- Each action's id starts with the pack name and matches its file name.
- Each action declares its tier, elevation need, reboot need and the areas it touches.
- Reversible actions declare `capture` and `rollback`. Irreversible actions set `irreversible: true` with a reason, and can't use `auto-undo`. At the `auto` tier they may only touch regenerable data.
- Every action has at least one `verify` check.
- Actions touching the network, display or input have a `deadman` block with a built-in check. Actions touching the boot entry change it through a try-once trial (`Start-BootTrial`).
- Every script reference (`name.ps1#Function`) points at a script and function that exist, and the script parses.
- Every reversible action is run for real, then undone, on a disposable machine (`jumpbag pack roundtrip`, in Windows Sandbox), or skipped with a stated reason. Packs with scripts have Pester tests.

## Reporting a problem

If an action can do harm its plan doesn't name, report it as described in [SECURITY.md](../SECURITY.md).
