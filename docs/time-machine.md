# Checkpoints, diff and rollback

JumpBag's actions undo themselves. Everything else doesn't: the agent's own shell commands, a debloat script, a `.reg` file, an installer. A checkpoint is the net for those.

For running a tweak or debloat tool (WinUtil, Win11Debloat, Sophia Script and others) under a checkpoint, and what each one leaves that rollback can't put back, see the skill's [tweak tools playbook](../skill/jumpbag/playbooks/tweak-tools.md).

```powershell
jumpbag checkpoint before-debloat      # save the state, about 15 seconds
# ... tweak away, by hand, with a script, or through the agent ...
jumpbag diff                           # what changed since the newest checkpoint, and who changed it
jumpbag rollback                       # what rollback would do; changes nothing
jumpbag rollback --yes                 # put it back
```

`jumpbag capture <target>` is a checkpoint of single items, taken before one change by hand: a registry key (`HKLM\...`), `service:<name>`, `task:<path>`, or a file or folder.

## What a checkpoint saves

| Area | What | Put back with |
| --- | --- | --- |
| `registry` | The keys where tweaks live: Explorer, privacy and content delivery, policies (HKCU and HKLM), `HKCU\Software\Classes`, Control Panel, the environment, Run keys, Winlogon, IFEO, multimedia, Windows Search, Defender settings, sound schemes, the default terminal, per-app GPU preference, speech and typing privacy, Windows Update and System Restore settings, offline maps, recommended troubleshooting, the .cab and .msi context menus, and all of `HKLM\SYSTEM\CurrentControlSet\Control` and `\Services`. Add more with `--registry <key>`. | Registry writes. Service start types go through `sc config`, so they apply now. The firewall policy is exported and imported with `netsh advfirewall` (elevated). Environment changes are broadcast to running programs. |
| `power` | Every power plan, which one is active, and each setting's effective value plugged in and on battery (read through Windows' power API, since a plan stores only what was overridden); each plan is exported too | `powercfg`: settings, the active plan, a deleted plan imported again, a new plan deleted |
| `tasks` | Every scheduled task: on or off, and its definition | `schtasks`: turned back on or off, re-created from the saved XML, or deleted |
| `files` | The hosts file, `.wslconfig`, both Startup folders, and local Group Policy (`System32\GroupPolicy`: tools that write its `Registry.pol` files would otherwise have Windows re-apply their policies at the next refresh, after rollback); more with `--file <path>` | The saved copy is written back; a file added since is moved to the checkpoint's `set-aside` folder, never deleted |
| `boot` | The boot configuration (BCD), elevated only | `bcdedit /import`: a boot hazard. Unlike the boot actions' changes, it isn't tried once and BitLocker isn't suspended for it, so have the BitLocker recovery key at hand first |
| `features` | Optional Windows features, on or off, elevated only | DISM; applies after a restart |
| `apps` | Installed programs, your Store apps, and the Store apps installed for all users | A Store app is registered again while its files are still on disk. Nothing else is reinstalled, and nothing installed since is uninstalled. |
| `defender` | Microsoft Defender's exclusions, elevated only | `Add-MpPreference` and `Remove-MpPreference` |

A checkpoint is about 5 MB. The newest 20 full checkpoints are kept, and separately the newest 20 captures and before-rollback ones. They live in `%LOCALAPPDATA%\JumpBag\checkpoints`, or wherever `JUMPBAG_CHECKPOINTS` points. Run elevated to save the areas that need administrator rights.

## Diff

`jumpbag diff [checkpoint] [--area a,b] [--json]` compares the saved state with now, read fresh. Registry changes are grouped as `services`, `firewall`, `power`, `environment`, `startup`, `policies`, `network`, `drivers` and `registry`. Service start types and firewall rules are shown by name. When a JumpBag action since the checkpoint changed a registry value or a service, diff names it (`[by <entry> <action>]`). Other changes aren't attributed yet, whoever made them.

Windows changes some things by itself: recent files, usage counters, DHCP leases, device lists, Windows Update, Defender and System Restore bookkeeping, search indexing, a few of Windows' own scheduled tasks it turns on and off. Those are left out, so a diff shows what someone changed. If you see noise that isn't yours, it's a bug: report the key.

Secure Boot update requests (`SecureBoot\AvailableUpdates`) are bits Windows clears once each update is in the firmware. A request completed since isn't a change. A request made since shows in diff, but Windows makes these requests itself too, so rollback never changes them: it lists them under "not put back".

Windows also sets up Store apps by itself: in a new account's first minutes, and after Store updates, it registers the apps installed for all users for you, with their file types, protocols, background tasks and firewall rules. Those aren't listed (diff says how many apps it set up), and rollback leaves them alone rather than strip a working app. A Store app removed for all users is listed, though rollback can't reinstall it. If Windows made firewall rules for Store apps since the checkpoint, rollback writes the saved firewall rules to the registry instead of importing the saved policy, which would drop the new ones, so they apply after a restart.

## Rollback

- Without `--yes` it shows what it would put back, with any hazard (putting back a disabled core service, a boot configuration), and what it can't.
- It saves the current state first, as a `before-rollback` checkpoint, so `jumpbag rollback <that id>` undoes the rollback.
- A file added since is moved into the checkpoint's `set-aside` folder, never deleted, and a checkpoint holding set-aside files is never pruned. A file that was too big or locked to copy at checkpoint time is listed without its content: rollback leaves it alone.
- A partial rollback is journaled as failed and lists what's left, but sets no safety stop: the state is known, and the stop would block the next rollback, which is the way out. An interrupted rollback can be finished by running it again, or undone by rolling back to its before-rollback checkpoint; any other interrupted change blocks rollback as it blocks every change.
- Afterwards it compares everything again, and reports whatever still differs.
- It's journaled. A full rollback marks as undone only the JumpBag actions since the checkpoint whose saved state the checkpoint covers, so a later `jumpbag undo` doesn't write stale state; others stay undoable.
- `--area` limits it to some areas. Changes that need administrator rights need an elevated terminal, and the rollback is refused up front without one.
- Like every change, it's refused while a safety stop is active. An elevated rollback refuses checkpoints another account could change, as `jumpbag run` does. It also refuses a checkpoint from another account or another PC.

**What it can't put back:** programs uninstalled since (reinstall them), deleted files that weren't in a saved folder, data that left the PC, firmware, and anything outside the saved areas. A key owned by TrustedInstaller may refuse the write; diff then still lists it.

## Tested

`tests\sandbox\Invoke-RoundTrips.ps1 -TimeMachine` runs [time-machine.ps1](../tests/sandbox/time-machine.ps1) in Windows Sandbox. It takes a checkpoint, then makes 50 debloat-style changes outside JumpBag: registry tweaks and policies, services, scheduled tasks (turned off, deleted and added), the hosts file, `.wslconfig`, a startup file, environment variables, a power setting (with powercfg), a firewall rule, a Defender exclusion and the boot menu timeout. It then checks that diff lists every one, that rollback puts every one back (each read again with Windows' own tools), and that a second diff finds nothing left. It passes when at least 40 apply and all of those are listed and put back.

The Sandbox has no Defender, no boot store it lets you export, no DISM feature list and a few settings already set, so 44 of the 50 apply there. For the boot, features and Defender areas, saving and comparing have been checked on a real PC, and the boot listing's parsing is unit-tested. Putting them back hasn't been run end to end yet.
