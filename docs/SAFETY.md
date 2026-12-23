# How JumpBag keeps changes safe

JumpBag gives your agent the same access to the PC that you have. It doesn't refuse risky work. It saves the old state first, tells you about the risk, and puts things back when a change goes wrong. This page explains how, and where the limits are.

## The rules

1. **Every change is recorded.** The journal says what each action changed, why, who asked for it, and how to undo it. `jumpbag journal` lists the changes.
2. **Undo takes one command.** An action saves what it will change before it changes it. `jumpbag undo <entry>` puts it back. `jumpbag undo --since <entry>` undoes that change and every later one. The action also saves the state right after its change. If something else changed that state later, undo stops, shows the difference and changes nothing. `--yes` puts the old state back anyway, and the undo's journal entry keeps what it replaced.
3. **JumpBag warns about hazards and never refuses them.** A hazard can stop Windows from starting, take away a protection or lock out sign-in. It can also break Windows' own files, wipe a disk, or delete your files or backups. The plan names the hazard, what can go wrong, and the way back. It runs only after your yes (`--yes`). The agent treats the same changes the same way when it uses its own shell.
4. **Some nets work without the agent.** A change that can cut the network or the display has a dead-man's switch. If the PC stops answering, JumpBag reverts the change by itself, even if the agent is gone.
5. **Every action checks its result.** If the check fails, JumpBag rolls the change back, and then checks the rollback too. A rollback that fails sets a safety stop. No new change can run until you run `jumpbag safety-stop clear`, though `jumpbag undo` still works.
6. **No telemetry.** JumpBag reports nothing to anyone. It also turns off the usage reports that the PowerShell engine inside it would send to Microsoft. The network tools, the checkup and the check after a network change send [test traffic](network.md). The checkup also asks GitHub whether a newer JumpBag is out. `get_devices` searches Windows Update if you ask it to. A few actions need the internet to repair Windows, update WSL, install a recovery tool or set the clock. What the tools read goes only to the AI client you run, and nothing is masked. To post output in public, use [`jumpbag snapshot --redact`](insight.md#privacy), which hides names and addresses.

## Hazards

[`Hazards.cs`](../src/JumpBag.Core/Safety/Hazards.cs) defines them. The engine looks for hazards in:

- the registry values that an action writes
- the paths, services and files that an action names in its preconditions (`registry_write_allowed`, `service_change_allowed`, `path_change_allowed` and `delete_allowed`)
- the commands in an action's apply script, with aliases, split lines and splatted parameters worked out
- the commands that `jumpbag exec` runs, the paths they delete (`Remove-Item`, `del`, `rd` and their aliases) and the `.reg` files they import

| Kind | What | What can go wrong | Way back |
| --- | --- | --- | --- |
| `boot` | Direct edits to the boot configuration (bcdedit, the BCD hive), Secure Boot state, programs that run before Windows starts | Windows doesn't start, or BitLocker asks for its recovery key | Undo. If Windows doesn't start, use Startup Repair or Safe Mode from Windows RE. Keep the recovery key at hand |
| `boot-trial` | A boot action's change to the boot entry (the hypervisor, test signing). JumpBag tries it once, on a copy that boots one time. The old entry stays the default, and BitLocker is suspended for that restart. After a kept change, the next boot change needs one more restart | Windows doesn't start with it | Restart. The old entry starts unchanged, and the change is dropped. Undo before the restart cancels it |
| `security` | Turning off Defender, Tamper Protection, the firewall or UAC. Defender exclusions, VBS and Memory Integrity, security services, software restriction and AppLocker policies. Turning off BitLocker | The PC is less protected until you turn it back on | Undo turns it back on. BitLocker has to encrypt the drive again |
| `sign-in` | The SAM and SECURITY hives, LSA, security providers, Winlogon's shell, Image File Execution Options, AppInit_DLLs, per-user handlers for programs and Settings, the Windows folder variables | Signing in or starting programs fails | Undo. If you can't sign in, use Safe Mode, or the Windows RE command prompt with `reg load` |
| `core-service` | Turning down or off a service that Windows needs to boot, sign in, update, stay secure or reach the network. It counts through `services.start-type.set` and through the service's registry key. Turning one back on isn't a hazard | Windows loses what the service does at the next start | Undo, while Windows still starts and signs in. If it doesn't, load the SYSTEM hive in Windows RE with `reg load` and set `Start` back |
| `driver` | Turning down a driver that Windows loads while it starts (Start 0 or 1). The filter drivers of a device class (`UpperFilters`, `LowerFilters`). Removing a driver from the driver store | The device stops working. Without a storage, boot or system driver, Windows doesn't start | Undo, while Windows starts. `drivers.backup` lets you reinstall. Otherwise use Windows RE and `reg load` |
| `disk` | `Format-Volume`, `Clear-Disk`, `Remove-Partition`, `diskpart`, `format` | Everything on the disk is gone | None once it runs. Check that it's the right disk, and keep a backup |
| `system-files` | Deleting, moving or overwriting files in System32 or SysWOW64. Deleting anything of Windows' own (the Windows folder, System Volume Information, Recovery, `pagefile.sys` and so on) or a whole drive. The owner and permissions of Windows, Program Files, ProgramData, System Volume Information or the Recycle Bin | Windows itself breaks | `sfc /scannow` and DISM `/RestoreHealth`, which are repair actions. Undo, for permissions. To free space there, use Disk Cleanup (`storage.disk-cleanup.run`) |
| `protected-key` | Taking ownership of a registry key that Windows protects (`registry.key-ownership.take`). Administrators become its owner, with full control of that one key | Windows Update or a repair can't update the key, and admin software can change it | Undo puts back the exact owner and permissions, TrustedInstaller included |
| `personal-data` | Deleting your files. That's anything in your profile or on a drive that JumpBag doesn't recognize as a cache, rebuildable or an app's. It includes a git repository's history, and a WSL distro (`wsl --unregister`) | You lose documents, photos, saves or projects | Undo, if they went to the Recycle Bin (`storage.files.recycle`). Otherwise only a backup or file recovery |
| `app-data` | Deleting an app's program or data (Program Files, ProgramData, AppData, Store packages). It includes data that no installed app matches, because only you know that it's unused | The app loses its settings, sign-ins or data, or stops working | Undo, if it went to the Recycle Bin. To remove an app, uninstall it instead |
| `other-account` | The owner and permissions of another account's profile, and deleting its files | That account can't open its files, or loses them | Undo puts back every item's owner and permissions. It also brings back files that went to the Recycle Bin |
| `recovery` | Deleting restore points, shadow copies or backups (`vssadmin delete`, `wbadmin delete`, `Disable-ComputerRestore`) | They can't put back this change or a later one | None once it runs. Make a new restore point or backup |
| `test-marker` | The marker for a disposable test PC (`HKLM\SOFTWARE\JumpBag\Testing`) | Round trips and scenarios will make real changes on this PC | Undo removes it |

Anything else runs at its tier.

## Tiers

| Tier | What happens |
| --- | --- |
| `auto` | It runs, and JumpBag logs it. Only for data that gets rebuilt, such as temp files and the DNS cache |
| `auto-undo` | It saves the undo, runs, and reports afterwards |
| `confirm` | It runs after your yes (`--yes`), with a restore point when Windows allows one |

A hazard needs your yes at any tier. When you run an action, a hazard gets the restore point too. `jumpbag exec`, `undo` and `rollback` don't make one.

## How changes run

### Your client's permission prompt

This is the one check that holds if something hijacks the agent. The agent asks you about a hazard, and then passes `--yes` itself. So JumpBag can't tell your yes from the agent's.

Don't auto-approve `jumpbag exec`, `jumpbag run`, `jumpbag undo`, `jumpbag rollback` or `jumpbag recipe apply`. Don't auto-approve `jumpbag safety-stop clear` or `jumpbag journal resolve` either, because they lift the stops described below.

### Admin rights

Changes run through `jumpbag.exe`, in the same terminal that the agent uses. The read-only tools read whatever that process can open. Only SYSTEM can open the SAM and SECURITY hives.

There are two ways to give the agent admin rights. Neither one asks you again for each change.

**Open a session.** `jumpbag session start` shows one UAC prompt. It starts an elevated process, the broker, for 2 hours by default and 12 at most.

- `jumpbag exec` runs commands through the broker. From a normal terminal, most of JumpBag's own commands use it by themselves. `jumpbag network`, `drivers fix`, `watcher scan` and `setup` don't. Run `jumpbag network capture` through `jumpbag exec`. The fixers and setup need an elevated terminal for admin changes. The read-only commands that use the session work even during a safety stop, so you can still look around.
- The broker borrows no other account's rights. Commands get the rights of the broker itself.
- Only your account can reach the broker, and never over the network. It runs commands only for the agent that started it, and for that agent's children. Your other programs can only see its status and end it, as the tray does. JumpBag still works in another agent or terminal meanwhile, but without administrator rights.
- Claude Desktop, VS Code and Cursor are made of several processes with the same name. There, the agent is the app's main process, so its MCP server and its terminals share the session. In a terminal you opened yourself, the agent is that window's shell. A session needs an agent or a shell as its owner. If you start one straight from the Run box or a shortcut, it has neither, so it doesn't start.
- The session takes a checkpoint first.
- It ends when its time is up, when you run `jumpbag session end` or end it from the tray, or when the agent exits. A command that's still running can finish.
- `exec` refuses the hazards it recognizes, unless you add `--yes`. It knows the common ones, not all of them. A program can do anything, and a script can decide what to do while it runs. So [your client's permission prompt](#your-clients-permission-prompt) is the real check.
- `exec` runs nothing during a safety stop or after an interrupted change.
- JumpBag records every command in the journal. `jumpbag undo` can't undo one, but `jumpbag rollback` to a checkpoint can. Stopping a command early with Ctrl+C blocks nothing.

**Or start your client as administrator.** Use "Run as administrator" on Claude Code, Cursor or a terminal.

### The agent's own commands

The agent can also change things with its own shell. `jumpbag undo` covers only JumpBag's actions, so those are the better choice when one fits.

When none fits, the agent takes a checkpoint first (`jumpbag checkpoint`, or `jumpbag capture` for one item). It treats hazards the same way, and shows you `jumpbag diff` afterwards. `jumpbag rollback` puts things back. [Checkpoints](time-machine.md) explains what a checkpoint covers.

### Stops

A safety stop or an interrupted change blocks every new change, approved or not, until you clear it. `jumpbag undo` still works during a safety stop, and you can retry an action whose rollback failed. The agent never clears a stop itself.

- To clear a safety stop, run `jumpbag safety-stop clear`.
- For an interrupted change, run `jumpbag undo`, or `jumpbag journal resolve` to keep the state it left.

To undo an administrator change, you need an elevated terminal or a session. Without one, JumpBag refuses before it starts.

### Other accounts on the PC

An elevated run refuses a program, pack or journal that another account could change. Otherwise that account could get administrator rights, and SYSTEM rights through the dead-man's switch. It counts a specific other account, or a group such as Users when someone else can sign in. It trusts you, Administrators, SYSTEM, TrustedInstaller and app containers that run as you.

These commands make the check when they run elevated: `run`, `undo`, `rollback --yes`, `checkpoint`, `capture`, `exec`, `recipe export`, `recipe drift`, `recipe apply`, `session start`, `journal settle` and `boot settle`.

- They check the program, the packs and the journal. `rollback --yes`, `checkpoint`, `capture`, `recipe apply` and `session start` also check the checkpoints folder. `recipe drift` and `recipe apply` also check the recipe.
- `network fix` and `drivers fix` make the check through `run` and `undo`. `setup --service` checks the folder that it installs from.
- They make a missing journal or checkpoints folder first, and check the permissions that it got.
- They check a link together with what it leads to, and refuse a link that they can't follow.

Elevated driver actions close the folder of driver backups to other accounts. A driver rollback and its undo refuse a backup that another account could change, and say why.

### Packs and recipes

Pack scripts are ordinary PowerShell: any command, .NET, modules. A pack's `commands` list says what it runs, but doesn't limit it.

[Recipes](recipes.md) run their steps the same way. Nobody signs them, so read one before you use it. `jumpbag recipe show` prints every step, command, check and file, and runs nothing from the recipe.

- `drift` and `apply` run the recipe's checks to see what's in place. A check with a hazard runs only with `apply --yes`.
- Only `show` downloads a recipe from git, and it runs as you, never through a session. `drift` and `apply` use the commit that `show` read.
- When they run elevated, `drift` and `apply` refuse a recipe folder that another account could change.
- `apply --yes` takes a checkpoint first.

### The dead-man's switch

After the change, the engine waits for a set time and then runs a built-in check. The check is `internet_reachable`, `gateway_reachable`, `dns_answers`, `display_active` or `display_confirmed`. If it fails, the engine reverts the change.

When an action needs administrator rights, a one-time SYSTEM task stands by as well. If `jumpbag.exe` dies during the wait, the task runs the check and keeps or reverts the change. The engine saves a failed check before it reverts. So if `jumpbag.exe` dies during the revert, the task doesn't run the check again. It finishes the revert. The task ends a day after it was due, and Windows then deletes it.

A boot trial has a SYSTEM task of its own, which settles the change after the restart. It has no end date, because the restart can come at any time. It's deleted when no boot change is left to settle. An elevated `jumpbag setup --remove` deletes the boot trial's task and the dead-man's switch tasks. It keeps the boot trial's task while a boot change still needs a restart, and says so.

### Restore points

These are an extra, and undo doesn't depend on them. Windows makes one a day at most, and only when System Protection is on.

## Accepted risks

We know about these and chose them. They aren't bugs.

1. **A hijacked agent can do anything you can.** Text on a web page, in a log or in a repository can steer an agent (prompt injection). In an elevated client or an open session, that includes administrator rights. Your client's permission prompt on each command is the check, for `jumpbag exec` and `jumpbag run ... --yes` too. If you auto-approve every command, that check is gone.
2. **Your model provider sees everything the tools return.** That includes the names and access point addresses of Wi-Fi networks, yours and your neighbours'. It also includes hardware addresses, user names, email addresses, and secrets stored in environment variables or the registry.
3. **Undo has limits.** It can't bring back data that left the PC, firmware changes, deleted data without a copy, or a wiped disk. A file that `storage.files.recycle` sent to the Recycle Bin comes back only while it's still there. If you emptied the bin, or Windows trimmed it, undo fails and sets a safety stop.
4. **"Leftover" app data is a guess.** JumpBag marks app data as a likely leftover when no installed app matches it and nothing touched it for 90 days. A portable app, or a tool without an uninstaller, looks the same. Deleting it is always an `app-data` hazard, and you approve one item at a time.
5. **Packs, scripts and recipes from other people run with full power.** Read them first. `jumpbag recipe show` prints everything a recipe runs, including the checks that `drift` runs.
6. **Malware that already runs as you can use JumpBag too.** It could change packs, the journal or JumpBag itself in your own folders. An elevated run, a session and the SYSTEM task would then use them. It could also start itself under the agent that has a session open, because the session checks which program a command comes from. Another account can't do this. UAC isn't a security boundary, and JumpBag doesn't try to be one.

## The pack checklist

`jumpbag pack validate` checks every pack. A pack that fails can't merge.

- `pack.yaml` has a lowercase name that matches its folder, a semantic version, a title, at least one maintainer and a minimum Windows build.
- Each action's id starts with the pack name and matches its file name.
- Each action states its tier, whether it needs elevation or a restart, and the areas it touches.
- A reversible action declares `capture`. It also declares `rollback`, unless it saves only registry values, which the engine puts back.
- An irreversible action sets `irreversible: true`, gives a reason, and can't use `auto-undo`. At the `auto` tier, it may touch only data that Windows or an app rebuilds.
- Every action has at least one `verify` check.
- An action that touches the network, the display or input has a `deadman` block with a built-in check.
- An action that touches the boot entry tries the change once (`Start-BootTrial`).
- Every script reference (`name.ps1#Function`) points at a script and a function that exist, and the script parses.
- Every reversible action runs for real and is undone on a disposable PC (`jumpbag pack roundtrip`, in Windows Sandbox), or gives a reason to skip that. Packs with scripts have Pester tests.

## Reporting a problem

If an action can do harm that its plan doesn't name, report it as [SECURITY.md](../SECURITY.md) explains.
