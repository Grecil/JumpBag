# Safety

JumpBag is for people who run their own PC and would rather be warned than refused. The agent gets what you have: every log, every key, full output, and administrator rights when you start it elevated. Safety comes from nets that catch a mistake, not fences that stop the work.

## The rules

1. **Everything is journaled.** Every action records what it changed, why, who asked, and how to undo it. `jumpbag journal` lists them.
2. **Undo is one command away.** Each action saves what it will change before changing it, and `jumpbag undo <entry>` puts it back. `jumpbag undo --since <entry>` puts back that change and every later one.
3. **Hazards are warned about and confirmed, never refused.** A change that can stop Windows starting, take away a protection, lock out sign-in or break Windows' own files is a hazard. The plan names it, with what can go wrong and the way back, and it needs the person's yes (`--yes`) before it runs.
4. **Nets that work without the agent.** A change that can cut the network or the display has a dead-man's switch: if the PC stops answering, it's reverted on its own, even if the agent dies.
5. **Verify, then commit.** Every action checks its result. A failed check rolls the change back, and the rollback is checked too. A failed rollback sets a safety stop: no further changes until `jumpbag safety-stop clear`.
6. **No telemetry.** JumpBag sends nothing anywhere. What the tools read goes only to the model client you run. `jumpbag snapshot --redact` masks names and addresses when you want to post output in public; what the agent reads is never masked.

## Hazards

Defined in [`src/JumpBag.Core/Safety/Hazards.cs`](../src/JumpBag.Core/Safety/Hazards.cs). The engine finds them in an action's declarative registry writes, in the paths, services and files its `registry_write_allowed`, `service_change_allowed` and `path_change_allowed` preconditions name, and in its apply script's parsed commands (aliases resolved, split lines joined, splatted parameters expanded).

| Kind | What | Can go wrong | Way back |
| --- | --- | --- | --- |
| `boot` | Editing the boot configuration (bcdedit, the BCD hive), Secure Boot state, programs that run before Windows starts | Windows doesn't start; BitLocker asks for its recovery key | Undo; Startup Repair or Safe Mode from Windows RE; keep the recovery key at hand |
| `security` | Turning off Defender, Tamper Protection, the firewall or UAC; VBS and Memory Integrity; security services; software restriction and AppLocker policies | The PC is exposed until it's turned back on | Undo turns it back on |
| `sign-in` | The SAM and SECURITY hives, LSA, security providers, Winlogon's shell, Image File Execution Options, AppInit_DLLs, per-user handlers for programs and Settings, the Windows folder variables | Signing in, or starting programs, fails | Undo; Safe Mode, or Windows RE's command prompt with `reg load` |
| `core-service` | Turning down or off a service Windows needs to boot, sign in, update, stay secure or reach the network (turning one back on isn't a hazard) | Windows loses what it provides at the next start | Undo restores the start type, offline too |
| `system-files` | Deleting, moving or overwriting files in System32 or SysWOW64; the owner and permissions of Windows, Program Files or ProgramData | Windows itself breaks | `sfc /scannow` and DISM `/RestoreHealth` (the repair actions); undo for permissions |
| `other-account` | The owner and permissions of another account's profile | That account loses access to its files | Undo puts every item's owner and permissions back |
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
- Changes run through `jumpbag.exe`, from the same terminal the agent uses. Changes that need administrator rights need that terminal elevated: start your agent (Claude Code, Cursor, a terminal) with Run as administrator. There is no other route to admin and no per-change dialog.
- The agent may also change things with its own shell. JumpBag's actions are the fast, verified, undoable path; when none fits, the agent says what it changed and how to put it back. Your client's permission prompts are the check on each command.
- Pack scripts are ordinary PowerShell in full language mode: any command, .NET, modules. A pack's `commands` list documents what it runs; it doesn't limit it.
- The dead-man's switch: during a change's window the engine checks a built-in condition (`internet_reachable`, `gateway_reachable` or `dns_answers`). For elevated runs, a one-off SYSTEM task settles the change if `jumpbag.exe` dies during the window.
- Restore points are a best-effort extra, not the net: Windows makes at most one a day, and only with System Protection on. Per-action capture is what undo relies on.

## Accepted risks

These are known and chosen. They are not bugs, and a review that finds them shouldn't reopen them.

1. **A hijacked agent can do anything you can.** Prompt injection from a web page, a log or a repository can steer an agent, and in an elevated client it has administrator rights. The checks are your client's permission prompts and the hazard approvals. Running with every command auto-approved is your call.
2. **Everything the tools return goes to your model provider**: Wi-Fi names, hardware addresses, user names, email addresses, and secrets stored in environment variables or the registry.
3. **Undo can't undo** data that left the PC, firmware changes, deleted data without a copy, or a wiped disk.
4. **Packs and scripts from other people run with full power.** Read them first.
5. **Malware already running as you can ride along**, for example by changing packs in your own folders that an elevated run then uses. UAC isn't a security boundary, and JumpBag doesn't try to be one.

## The pack checklist

`jumpbag pack validate` checks every pack. A pack that fails can't merge.

- `pack.yaml` has a lowercase name matching its folder, a semantic version, a title, at least one maintainer and a minimum Windows build.
- Each action's id starts with the pack name and matches its file name.
- Each action declares its tier, elevation need, reboot need and the areas it touches.
- Reversible actions declare `capture` and `rollback`. Irreversible actions set `irreversible: true` with a reason, and can't use `auto-undo`. At the `auto` tier they may only touch regenerable data.
- Every action has at least one `verify` check.
- Actions touching the network, boot, display or input have a `deadman` block with a built-in check.
- Every script reference (`name.ps1#Function`) points at a script and function that exist, and the script parses.
- Every reversible action is run for real, then undone, on a disposable machine (`jumpbag pack roundtrip`, in Windows Sandbox), or skipped with a stated reason. Packs with scripts have Pester tests.

## Reporting a problem

If an action can do harm its plan doesn't name, report it as described in [SECURITY.md](../SECURITY.md).
