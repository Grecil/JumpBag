# Checkpoints, diff and rollback

You can undo JumpBag's own actions. Other changes have no undo: the agent's own shell commands, a debloat script, a `.reg` file, an installer. For those, take a checkpoint first.

```powershell
jumpbag checkpoint before-debloat      # save the state, about 15 seconds
# ... tweak away, by hand, with a script, or through the agent ...
jumpbag diff                           # what changed since the newest checkpoint, and who changed it
jumpbag rollback                       # what rollback would do; changes nothing
jumpbag rollback --yes                 # put it back
```

To save one item before you change it by hand, use `jumpbag capture <target>`. The target is a registry key (`HKLM\...`, `HKCU\...` or `HKCR\...`), `service:<name>`, `task:<path>`, or a file or folder. If it doesn't exist yet, JumpBag says so, and says what rollback will do if it appears.

Before you run a tweak tool such as WinUtil, Win11Debloat or Sophia Script, read the [tweak tools playbook](../skill/jumpbag/playbooks/tweak-tools.md). It says what each tool leaves that rollback can't put back.

## What a checkpoint saves

| Area | What it saves | How rollback puts it back |
| --- | --- | --- |
| `registry` | The keys where tweaks live, listed below. Add more with `--registry <key>` | It writes the values. Service start types go through `sc config`, so they apply now. The firewall policy goes through `netsh advfirewall` (elevated). Running programs hear about environment changes |
| `power` | Every power plan, which one is active, and each setting's value plugged in and on battery. It reads them through Windows' power API, because a plan stores only what someone changed. It exports each plan too | `powercfg` sets the settings and the active plan, imports a deleted plan, and deletes a new one |
| `tasks` | Every scheduled task: whether it's on, and its definition | `schtasks` turns it on or off, creates it again from the saved XML, or deletes it. Without administrator rights a checkpoint doesn't see every task. Rollback never deletes a task that the checkpoint may have missed |
| `files` | The hosts file, `.wslconfig`, both Startup folders and local Group Policy (`System32\GroupPolicy`). Add more with `--file <path>` | It writes the saved copy back. A file added since moves to the checkpoint's `set-aside` folder. So does a newer version that the checkpoint taken before the rollback couldn't copy. Rollback never deletes either. It removes a link added since, but not what the link leads to |
| `boot` | The boot configuration (BCD), elevated only | It copies each changed entry back from the saved copy, which is a boot hazard. Unlike the boot actions, it isn't tried once, and BitLocker isn't suspended. Have the BitLocker recovery key at hand first |
| `features` | Optional Windows features, on or off, elevated only | DISM. It applies after a restart |
| `apps` | Installed programs, your Store apps, and the Store apps installed for everyone | It registers a Store app again if its files are still on disk. It reinstalls nothing else, and uninstalls nothing |
| `defender` | Microsoft Defender's exclusions and other lists (elevated only), and the settings that `Set-MpPreference` can change. Not the exclusions for one attack surface reduction rule, nor the proxy bypass list | `Set-MpPreference`, `Add-MpPreference` and `Remove-MpPreference`. Tamper Protection can block a setting that lowers protection. Rollback then names it. Only the Windows Security app can change Tamper Protection itself |

The `registry` area covers:

- **Windows settings:** Explorer, Control Panel, Windows Search and the default terminal
- **Sound and graphics:** sound schemes, multimedia, and the GPU choice for each app
- **Smaller ones:** offline maps, the .cab and .msi context menus, and recommended troubleshooting
- **Privacy:** privacy and content delivery, speech and typing
- **Policies:** in HKCU and HKLM
- **Startup and sign-in:** Run keys, Winlogon, Image File Execution Options
- **System:** the environment, Defender's Tamper Protection, Windows Update and System Restore settings, `HKCU\Software\Classes`, and all of `HKLM\SYSTEM\CurrentControlSet\Control` and `\Services`

Group Policy files are there for a reason. Some tools write `Registry.pol` files. If those stayed, Windows would apply their policies again after a rollback.

A checkpoint takes about 5 MB. JumpBag keeps the newest 20 full checkpoints, and separately the newest 20 captures and before-rollback ones. They're in `%LOCALAPPDATA%\JumpBag\checkpoints`, or in the folder that `JUMPBAG_CHECKPOINTS` names. To save the areas that need administrator rights, run it elevated.

## Diff

`jumpbag diff [checkpoint] [--area a,b] [--json]` compares the saved state with the state now.

It sorts registry changes into `services`, `firewall`, `power`, `environment`, `startup`, `policies`, `network`, `drivers` and `registry`. It shows service start types and firewall rules by name. If a JumpBag action changed a registry value or a service, diff names it (`[by <entry> <action>]`). It can't yet say who made the other changes.

### What diff leaves out

Windows changes some things by itself, and diff doesn't show those. They include recent files, usage counters, DHCP leases, device lists and search indexing. They also include the records of Windows Update, Defender and System Restore, and a few scheduled tasks that Windows turns on and off. If you see a change that nobody made, that's a bug. Please report the key.

Some things need more explanation:

- **Updates.** Windows, Defender, drivers and apps write new paths and versions when they update. The old ones name files that aren't in use any more. So diff leaves out most of what an update writes. Examples are driver dates, feature switches that Microsoft sends, and firewall rules that an app makes again. For the rest it shows one line, such as the new version, under "not put back".
  - If Windows was updated since the checkpoint, diff says so. An update can still change a few settings that diff can't tell from yours.
  - If the path now leads to a different program, or to a file that isn't there, rollback does put the old one back.
- **Network adapters that come or go**, such as a VPN's, a virtual machine's or a USB adapter's. Their settings come and go with them.
- **Registry keys without a value.** Windows makes and deletes these all the time.
- **The firmware's own boot entries**, such as the entry for a network start. The PC writes them, not Windows.
- **Secure Boot updates** (`SecureBoot\AvailableUpdates`). Windows clears each bit once that update is in the firmware, so a finished request isn't a change. A new request shows in diff. But Windows makes these requests too, so rollback never changes them, and lists them under "not put back".
- **Store apps that Windows sets up.** In a new account's first minutes, and after Store updates, Windows registers apps for you, with their file types, background tasks and firewall rules. Diff only says how many. Rollback leaves them alone, because taking them back would break a working app.
  - If a Store app was removed for everyone, diff lists it, but rollback can't reinstall it.
  - If Windows made firewall rules for Store apps since the checkpoint, importing the old policy would drop them. The same goes for a rule that an app update made again for its new version. So rollback writes the saved rules to the registry instead, and they apply after a restart.

## Rollback

- **It shows you first.** Without `--yes`, it only shows what it would put back, any hazard, and what it can't put back.
- **You can undo it.** It saves the current state first, as a `before-rollback` checkpoint. `jumpbag rollback <that id>` takes you back.
- **It never deletes a file.** A file added since moves to the checkpoint's `set-aside` folder, and gets that folder's permissions. A link added since is removed, and the rollback names what it leads to. JumpBag never removes a checkpoint that holds such files. If a file was too big or locked when you took the checkpoint, rollback leaves it alone.
- **It checks itself.** Afterwards it compares everything again and reports what still differs.
- **It can finish in part.** The journal then shows it as failed and lists what's left, but there's no safety stop. A stop would block the next rollback, which is the way out.
- **You can repeat it.** If a rollback was interrupted, run it again, or roll back to its before-rollback checkpoint. Any other interrupted change blocks rollback, as it blocks every change.
- **It leaves JumpBag's own tasks alone.** The tasks under `\JumpBag\` in Task Scheduler wait for a boot trial, a dead-man's switch or the end of a Defender pause. Diff leaves them out, and rollback never deletes or changes them. To cancel a boot trial or end a Defender pause, undo that change. Undo deletes its task.
- **Undo still checks.** Rollback doesn't mark JumpBag's actions as undone. Before `jumpbag undo`, JumpBag compares the PC with the states the action saved before and right after its change. If the PC matches neither, undo stops and shows the difference. After a rollback to a checkpoint from before the change, the PC matches the state before the first change to it. Undo of that change then goes ahead. Undo of a later change to the same thing stops and shows the difference.

`--area` limits a rollback to some areas. If a change needs administrator rights and you don't have them, rollback refuses before it starts. It also refuses:

- during a safety stop, like every change
- a checkpoint from another account or another PC
- when it runs elevated, a checkpoints folder that another account could change

**What it can't put back:**

- programs you uninstalled, which you have to install again
- deleted files that weren't saved
- data that left the PC, and firmware
- anything outside the saved areas

A key that TrustedInstaller owns may refuse the write. In that case diff still lists it.

## Tested

`tests\sandbox\Invoke-RoundTrips.ps1 -TimeMachine` runs [time-machine.ps1](../tests/sandbox/time-machine.ps1) in Windows Sandbox. It takes a checkpoint and makes 51 changes outside JumpBag, like those of a debloat script:

- registry tweaks, policies and environment variables
- services, a power setting, a firewall rule and a Defender exclusion
- scheduled tasks that are turned off, deleted and added
- the hosts file, `.wslconfig` and a startup file
- a Windows feature and the boot menu's timeout

Then it checks three things. Diff must list every change. Rollback must put each one back, as Windows' own tools read it. A second diff must find nothing. The test passes when at least 40 changes apply, and all of those are listed and put back.

Only 44 of the 51 apply in Windows Sandbox. It has no Defender, no boot store to export and no DISM feature list, and it already has some of the settings.

So we also run the test in a virtual machine with a full Windows 11 (`-IAmInADisposableVm`). In the last run, on 20 December 2026, 49 of the 51 changes applied. The other two can't work there: Windows protects the Widgets policy, and one task doesn't exist. Diff listed all 49, rollback put all 49 back, and the second diff found nothing. We then added and changed boot entries, and rolled that back too. The boot configuration was the same as before, also after a restart.

To see what diff shows after normal use, we also compare old checkpoints on a PC that someone works on. A checkpoint from two weeks earlier, with many updates in between, listed 57 changes. Rollback offered to put back 11 of them.
