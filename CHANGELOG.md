# Changelog

## 0.2.0

This version is about graphics problems. JumpBag now sees when the graphics driver stops responding, and reads the heat and power of NVIDIA cards. A new playbook covers games that crash and DirectX errors. It also shows which program has a file open, and lists your restore points.

**To install or update:** download the zip for your PC, unzip it, and run `.\jumpbag.exe setup` from a normal terminal. Most PCs need `win-x64`. Setup keeps your settings, the list of changes and their undo. If you installed the watcher, also run `jumpbag setup --service` from an admin terminal. The new watcher rules need that.

### Known issues

- **JumpBag isn't code-signed yet.** SmartScreen may show a warning, and Smart App Control blocks it.
- **The ARM64 version is untested.** It hasn't run on an ARM PC yet. If you try it, tell us how it went.
- **Temperature and power work for NVIDIA cards only.** For AMD and Intel graphics, JumpBag shows the load but not the heat.
- **We haven't tested JumpBag with another firewall app.** If you use one and a report still says that your firewall is off, tell us which one it is.
- **You may see more than one UAC prompt.** An admin session belongs to the agent process that opened it. Some apps restart that process between messages, which ends the session early. We saw this in T3 Code.

If something doesn't work, open a [GitHub issue](https://github.com/Grecil/JumpBag/issues).

### Changes since 0.1.0

- **`get_crash_history` shows graphics driver resets.** Sometimes the graphics driver stops responding, and Windows restarts it without a blue screen. A game closes or the screen goes black for a moment. JumpBag now lists each time, and the errors that NVIDIA's driver logs itself.
- **The watcher tells you when that keeps happening.** It has two new rules, one for Windows' event and one for NVIDIA's.
- **A graphics playbook for the agent.** It covers driver resets, games that crash or go black, DirectX error codes, missing files such as `d3dx9_43.dll`, a hot GPU, and which GPU an app uses.
- **A new tool shows which program has a file open.** Use it when Windows says that a file is in use, or when a folder can't be deleted. It's `get_file_locks` for the agent and `jumpbag locks <path>` in a terminal. It tells you how to free the file and closes nothing itself.
- **`get_activity` reads the temperature and power of NVIDIA cards.** It says when a card slows down because it's too hot or because of its power supply, and for how long that happened earlier.
- **`get_recovery_options` lists restore points.** It also shows how much space they use on each drive, and the limit. This needs admin rights. Without them, the report used to say that the PC has no shadow copies. Now it says what's missing.

## 0.1.0

This is the first full release of JumpBag. It gives an AI agent 39 tools that find out what's wrong with a Windows PC, and 117 actions that fix things. Most of the actions can be undone. The [README](https://github.com/Grecil/JumpBag#readme) explains what it does.

**To install or update:** download the zip for your PC, unzip it, and run `.\jumpbag.exe setup` from a normal terminal. Most PCs need `win-x64`. Setup keeps your settings, the list of changes and their undo. If you installed the watcher, also run `jumpbag setup --service` from an admin terminal.

### Known issues

- **JumpBag isn't code-signed yet.** SmartScreen may show a warning, and Smart App Control blocks it.
- **The ARM64 version is untested.** It hasn't run on an ARM PC yet. If you try it, tell us how it went.
- **We haven't tested JumpBag with another firewall app.** If you use one and a report still says that your firewall is off, tell us which one it is.
- **You may see more than one UAC prompt.** An admin session belongs to the agent process that opened it. Some apps restart that process between messages, which ends the session early. We saw this in T3 Code.

If something doesn't work, open a [GitHub issue](https://github.com/Grecil/JumpBag/issues).

### Changes since 0.1.0-beta.4

- **Rollback puts Defender's settings back.** It used to write them to the registry, where only Defender can write, so Windows refused. Now a checkpoint saves the settings through Defender, and rollback sets them the same way. It covers exclusions, attack surface reduction rules and controlled folder access too. Tamper Protection still has to be changed by hand, in the Windows Security app. While it's on, it can block a setting that lowers protection, and rollback names that setting. This needs a checkpoint taken with this version.
- **Admin sessions and the tray icon start without a security warning each time.** Windows marks files that you download, and setup used to copy that mark. So Windows stopped the installed programs with an "unknown publisher" window. Now the installed copy has no mark, as with other installers.
- **Names with accents are read correctly.** An account name such as `Zoë` came back with a broken letter when an agent ran JumpBag. The output of older Windows tools had the same problem.
- **Setup works with Codex when your user folder has an apostrophe**, as in `C:\Users\O'Neil`. It used to fail for Codex only.
- **Removing Store apps works on Windows 10.** `debloat.app.remove` failed there every time, because it could not load Windows' own tools for Store apps.
- **Adding and removing keyboards works on Windows 10**, where it failed for the same reason. On every version of Windows, you can now add languages that Windows renames, such as Japanese (`ja-JP` becomes `ja`) and Chinese.
- **An admin session in one agent no longer blocks JumpBag elsewhere.** While it was open, most commands in your other agents and terminals failed. Now they run without administrator rights, and say so.
- **Three more actions ask for administrator rights:** turning off Recall, turning off web results in Start, and clearing the DNS cache. Without a session, the first two always failed. The third fails since a recent Windows update.
- **`get_repair_status` could take over a minute** after a large Windows update. Now it takes a few seconds.
- **Suggested commands keep your folders.** If you use `--journal`, `--packs` or `--checkpoints`, the commands that JumpBag suggests now repeat them. So you can copy a command and run it as it is.
- **`get_activity` leaves out JumpBag's own work.** It used to count its own checks, so the processor looked busier than it was. Now it shows JumpBag's share separately, and says so when that share is large.
- **The checkup tells you about a new version.** It asks GitHub for the list of JumpBag's releases. The request says nothing about you or your PC, and JumpBag never updates by itself.
- **A second change waits for the first.** An agent often starts several changes at once. All but the first failed right away. Now each one waits up to 90 seconds for its turn, and so does `jumpbag exec`.
- **Leftover files no longer mean "restart first".** Printer drivers and some installers leave files that Windows replaces at the next restart. JumpBag used to call that a pending restart, and to put it before everything else. Now only Windows Update and changes to Windows itself count. The leftover files get a finding of their own.
- **The watcher names the blue screen behind an unclean restart.** Some blue screens leave no crash dump, so the watcher only said that Windows restarted without shutting down. Now it adds the stop code that Windows recorded.
- **Starting a VM no longer looks like a failing drive.** Windows can write disk errors when the virtual disk of a VM goes away. The watcher took them for errors of the PC's own drive. Now it skips those.
- **The checkup leaves out failed updates that have installed since.**
- **A curly apostrophe in a path could end a PowerShell command early.** PowerShell reads it like a straight one. So a recipe in a folder such as `It’s mine` failed, and a crafted name could run a command. Rollback of a Store app had the same problem.
- **`get_disk_usage` shows the space that files take on the disk.** It used to add up their lengths, so compressed and sparse files looked bigger than they are. It also names the action that empties the Recycle Bin.
- **An action with missing parameters says what each one takes**, and lists them all at once.
- **`jumpbag <command> --help` shows the help for that command.** Most commands used to call it an unknown option.
- `get_power_status` explains the ACPI Wake Alarm as what it is: a timer that Windows or an app set. It used to say that someone pressed a key or moved the mouse.
- `get_boot_performance` says when Windows didn't time the last start.
- `get_system_overview` shows the name of the PC's product line, where the model is only a code.
- `get_activity` no longer says that all reading and writing is on the disk. Network traffic and files in memory count too.
- The skill covers a touchpad, keys or a keyboard backlight that stopped working.

## 0.1.0-beta.4

This version fixes the problems that a full audit of the program found. Most of them were in undo, rollback and the reports. If you have an earlier beta, please update before you use `jumpbag undo` or `jumpbag rollback` again.

**To install or update:** download the zip for your PC, unzip it, and run `.\jumpbag.exe setup` from a normal terminal. Setup keeps your settings, the list of changes and their undo. If you installed the watcher, also run `jumpbag setup --service` from an admin terminal. The [README](https://github.com/Grecil/JumpBag#install) has the details.

**Before you update:** six actions save their old values in a new way. If you want to undo one of those changes, do it with the version that you have now. The first section names them.

### Actions and undo

- **Undo could throw away a change that something else made later.** An installer or a command could change a value after a JumpBag action did. Undo then wrote the old value back without a word. Now each action also saves the state right after its change. When the PC matches neither the state before nor the state after, undo stops, shows the difference, and changes nothing. That's true at every tier. `--yes` puts the old state back anyway, and the undo's journal entry keeps what it replaced. Changes made with an earlier version have no saved state after the change, and undo puts them back as before. The six actions below are an exception.
- **Undo of older changes is refused for six actions.** They are `accounts.uac.set`, `updates.active-hours.set`, `updates.pause`, `persistence.winlogon.reset`, `persistence.ifeo-debugger.remove` and `persistence.appinit.clear`. They save their old values in a new way, so they are now version 2.0.0. If you changed one of these with 0.1.0-beta.3 or earlier, `jumpbag undo` refuses it and changes nothing. `jumpbag undo --since` stops before it undoes anything when one of these is in the group, and names it. Undo the other changes one by one with `jumpbag undo <id>`, newest first. A checkpoint from before the change can put it back with `jumpbag rollback <checkpoint>`. For `persistence.appinit.clear`, a normal checkpoint from 0.1.0-beta.3 or earlier holds only the values for 64-bit programs. New ones also hold the values for 32-bit programs. Changes that you make from now on can be undone as usual.
- **Undo of a registry edit failed when the old value had an unusual type or size.** Now every action that saves registry values puts them back with their exact type and data. An old value of a type that JumpBag didn't know, saved by 0.1.0-beta.3 or earlier, still can't be put back. Undo now says so before it changes anything.
- **Undo now names the hazard that you approved for the change**, because it writes the same places again. It also names a hazard in the old value that it puts back. `jumpbag undo --since` names them too.
- **The network and driver doctors could overwrite a later change.** When you let `jumpbag network fix` or `jumpbag drivers fix` put its changes back, it didn't check whether something else changed them later. Now it shows what else changed, and asks you to type `yes`.
- **Clearing a cache said it worked even when files were left.** Now it fails when files are left that no program holds, and says why. It still skips files that a program holds. The same goes for old temp files. `storage.disk-cleanup.run` fails when Windows' own tool reports an error.
- **A driver rollback said it worked even when Windows put the same driver back.** Now it fails then, and also when JumpBag can't read which driver is in use. If the backup for an undo is missing, the message names the folders where earlier backups went.
- The classic right-click menu, the left-aligned taskbar and End task in the taskbar menu need Windows 11, and End task needs version 23H2. On an older version, these actions now stop before they change anything.
- Turning a core service back on through its registry key is no longer a hazard for services that are also protections, such as Windows Firewall.
- JumpBag checks an action's script for the same risky commands as `jumpbag exec`. This matters for packs from other people.
- **A full disk could block every later change.** When JumpBag couldn't write the record of a new change, it left a marker behind. Later changes then stopped for an interrupted change that never happened. Now it removes the marker. A failed save during the dead-man's switch wait no longer skips the check either.
- For an interrupted change that can't be undone, JumpBag no longer tells you to undo it.
- When an action's own rollback script fails but the old state is back anyway, undo still counts as done. Now it also shows the script's error.
- A registry number with leading zeros, such as `007`, is refused before anything is written.
- **`jumpbag undo --since` didn't compare first.** Now it compares the whole group before it undoes any of it, at every tier. If something else changed the state, it shows the differences and changes nothing. With `--yes`, it lists what each undo replaced. It also knows that two spellings of a registry path, such as `HKCU` and `HKEY_CURRENT_USER`, are the same place. They no longer show up as a difference.
- **A driver rollback could use a backup that another account could change.** Now elevated driver actions close `%ProgramData%\JumpBag\driver-backups` to other accounts. A rollback and its undo refuse a backup that another account could change, and say why. A rollback checks the backup before it removes the driver.
- **The dead-man's switch could run its check twice.** If `jumpbag.exe` stopped while it reverted a change after a failed check, the backstop task ran the check again. If the check passed by then, the change stayed. Now the engine saves the failed check before it reverts, and the task finishes the revert. The task waits up to 30 seconds for the journal. It ends a day after it was due, and Windows then deletes it.
- **JumpBag's own commands (`jumpbag run`, `undo`, `rollback` ...) stopped after an hour when they went through a session.** A long repair could be cut off. Now they can run for up to 24 hours. A step of a recipe had the same limit, and now gets 24 hours too.

### Boot changes

- **A power loss while JumpBag set up a boot trial could leave the trial with nothing to settle it.** Now JumpBag writes the trial's record and its task first, and sets the one-time boot last.
- **The boot trial could settle while another change ran, and the journal didn't say what happened.** Now it waits for the journal, and writes the result into the entry of the change. A dropped change shows as rolled back.
- **A boot change right after a kept one could go wrong.** Until the next restart, Windows still runs from the copy of the boot entry. Now a new boot change waits for one more restart.
- `jumpbag boot settle` in an elevated terminal makes the same check as `jumpbag journal settle`. It checks the setting names in the trial's record, and says in one line when the record is damaged.
- When JumpBag can't delete the boot trial's task, the journal entry of the change now says so. If the task is still there, it runs again at the next start and tries once more.
- The boot trial's task has no end date, because the restart can come at any time. It's deleted when no boot change is left to settle.

### Checkpoints and rollback

- **Rollback marked JumpBag's actions as undone, though it didn't always put back what they changed.** Undo and recipe export then skipped them. Now rollback leaves the journal as it is. Undo compares the PC with the saved state, and export checks each setting on the PC.
- **Rollback could delete or re-create JumpBag's own tasks.** These are the task that ends a Defender pause and the task that settles a boot trial. Now `diff` and `rollback` leave the tasks under `\JumpBag\` alone. Undo of that change deletes its task.
- `diff` no longer names an undone action as the cause of a change.
- **Rollback didn't put back the proxy settings that Windows uses.** It put back only a copy of them, and `diff` didn't show the rest. Now both cover all of them. Checkpoints from earlier versions don't hold these settings, and rollback leaves them alone.
- **A file that rollback set aside could block later commands with administrator rights.** The file kept its old permissions, so another account could sometimes change it. Now it gets the permissions of the checkpoint's folder. Rollback removes a link that was added since, and names what it leads to. It doesn't touch that file.
- **Rollback could overwrite the wrong file through a link.** If a link had replaced a saved file since the checkpoint, rollback wrote the old content to the file that the link leads to. Now it removes the link and puts the saved file back in its place.
- **Rollback could leave hibernation off when it was on before.** This happened when Windows had no saved value for it at the checkpoint. Now rollback works out what Windows used then.
- **Rollback of the firewall could drop a rule that an app needs.** When an app update made its rule again for the new version, importing the old policy removed it. Now rollback writes the saved rules to the registry instead, and they apply after a restart.
- JumpBag skips a checkpoint whose record names another folder. So a damaged or changed record can't make it delete the wrong folder.

### Recipes

- **`recipe export` could write a setting that a rollback took away.** Now export checks each setting on this PC. It writes one that isn't in place as a comment, with a note. Uncomment it to include it.
- `jumpbag recipe apply --packs` with a relative path works. So do `--journal` and `--checkpoints`.
- A recipe with the same key twice in one place is refused. Before, only the last one counted, without a word.

### Sessions and setup

- **JumpBag could start a program from the current folder.** Windows looks there first for a program such as `powershell`, `git` or `explorer`. A file with that name in the folder where JumpBag ran could start in its place, with JumpBag's rights. Now JumpBag turns that search off for itself (`NoDefaultCurrentDirectoryInExePath`). The commands you run through `exec` and recipes get the setting that you had.
- **A session started from the Run box belonged to the whole desktop.** Every program that you started from the desktop could then use it. Now a session needs an agent or a shell as its owner. From the Run box or a shortcut it doesn't start, and JumpBag tells you to use your agent or a shell in a terminal. The same goes for Task Manager and PowerToys Run.
- **More elevated commands check who else can change JumpBag's files.** Now `checkpoint`, `capture`, and `exec` in an elevated terminal make the check too. `rollback` and `recipe apply` check the whole checkpoints folder. JumpBag makes a missing journal or checkpoints folder first, so that it can check it. It also checks where a link leads, and refuses a link that it can't follow.
- **`jumpbag.exe` no longer unpacks files to your TEMP folder.** The zip now has four DLLs from Microsoft beside the programs: `getfilesiginforedist.dll`, `microsoft.management.infrastructure.native.unmanaged.dll`, `PowerShell.Core.Instrumentation.dll` and `pwrshplugin.dll`. Keep them there if you move the folder.
- **Read-only commands ignored options that they don't know.** A typing mistake could give you a different report from the one you asked for. Now they say `Unknown command`, show the help and exit 2. That includes `--help` after such a command. Use `jumpbag help`. `boot status`, `boot settle` and `watcher scan --days` do the same.
- When `exec` refuses a hazard, it now also tells agents that use the MCP tool how to pass your yes.
- YamlDotNet, the library that reads packs and recipes, is now version 18.1.2. It fixes a known security problem in the older version.
- **`jumpbag setup --remove` left JumpBag's scheduled tasks behind.** Now, elevated, it deletes the dead-man's switch tasks and the boot trial's task. It keeps the boot trial's task while a boot change still needs a restart, and says so. It names a task that it can't delete, and exits 1. Without admin rights, it names the tasks that it can see. If it sees none but JumpBag's task folder is there, it tells you to run it again from an elevated terminal.

### Reports

- **`get_repair_status` could miss failed updates, and listed updates that installed later.** This was a known issue in 0.1.0-beta.3. Now it reads failed updates from the System log, and leaves out Store apps. It also leaves out an update that installed later. That's the same update, or one with the same name once KB numbers, the year and month, and version numbers are taken out. So next month's cumulative update, or a newer version of a driver, counts.
- **The checkup guessed how serious a finding was from its words.** So it could call a harmless note a problem. Now the tools list what is broken now under `problems`, apart from `findings`, and the checkup shows those first. Most other findings are warnings.
- **`get_security_status` also lists other firewall apps.** When another firewall is on, it's no longer a problem that Windows Firewall is off. `get_sharing_status` and `diagnose_network` don't warn about it then either.
- `get_crash_history` says so when the System log starts later than the days that you asked for.
- **If you have a script that reads the reports, check it.** A Windows service is now `{ state, startMode }` instead of text. This changes `updateServices` in `get_repair_status`, `services` in `get_audio_devices`, `supportService` in `get_bluetooth` and `spooler` in `get_printers`. It also changes `services` and `remoteDesktop.service` in `get_sharing_status`, and `wsl.service` in `get_wsl_status`. `services` in `get_sharing_status` was a list, and now has the service names as keys. The name of the WSL service is in the new field `wsl.serviceName`.
- **Blue screens were counted in several places, with different results.** Now only `get_crash_history` counts blue screens and unexpected shutdowns. `get_hardware_health` and `get_boot_performance` no longer have those fields. A blue screen and the restart after it are one finding in the checkup.
- The disk report finds the disk of a WSL distro when the file has a name of its own.
- When `.wslconfig` has the same setting twice, `get_wsl_status` shows the first one, as WSL uses it.
- `get_wsl_status` says `not set` when the boot configuration doesn't list the hypervisor setting.
- The checkup reads safety stops from the journal that you set with `JUMPBAG_JOURNAL`.
- Advice from the watcher named skills that don't exist. Now it names the right playbook of the `jumpbag` skill.

### For pack authors

- An action that saves only registry values needs no `rollback` script. The engine puts the values back.
- `set_registry` can take its values from the action's parameters. A literal value can't start with `$` or hold `${name}`.
- `jumpbag pack validate` reports three more mistakes: a key written twice, a `set_registry` value that names a parameter the action doesn't have, and a number with leading zeros. A pack with one of them still loads.
- The [guide for pack authors](https://github.com/Grecil/JumpBag/blob/main/docs/pack-authoring.md) names all the cmdlets that the engine adds.

### Removed

- `jumpbag repair fix`. Start with `get_repair_status`, and run the repair actions that it points to. `jumpbag drivers fix` and `jumpbag network fix` stay.

### Before you install

- **Your AI provider sees what the tools read.** Nothing is masked. It can include user names, Wi-Fi names, and secrets stored in environment variables or the registry. JumpBag itself has no telemetry.
- **The programs aren't code-signed yet.** SmartScreen or your antivirus may warn you. With Smart App Control on, Windows won't start them. Some versions of Windows can't turn Smart App Control on again without a reinstall.
- **Undo has limits.** It can't bring back a wiped disk, or deleted data that has no copy. See the [accepted risks](https://github.com/Grecil/JumpBag/blob/main/docs/SAFETY.md#accepted-risks).
- **Keep your AI client's permission prompt on** for `jumpbag run`, `jumpbag exec`, `jumpbag undo`, `jumpbag rollback` and `jumpbag recipe apply`. That's where you approve changes.

### Known issues

- **The ARM64 version is untested.** It hasn't run on an ARM PC yet. If you try it, tell us how it went.
- **We haven't tested JumpBag with another firewall app.** If you use one and a report still says that your firewall is off, tell us which one it is.
- **You may see more than one UAC prompt.** An admin session belongs to the agent process that opened it. Some apps restart that process between messages, which ends the session early. We saw this in T3 Code.
- **Rollback can't restore every Defender setting.** Windows refuses some, and rollback names them. To set one yourself, use `Set-MpPreference` in an admin terminal.
- **With a journal of your own (`--journal`), the undo command that JumpBag suggests leaves that option out.** Add it yourself. Without it, the command changes nothing.
- **`get_activity` counts JumpBag's own work.** Right after a checkup, the processor looks busier than it is.
- **JumpBag doesn't tell you about new versions.**

### Tell us how it went

Paste the [tester prompt](https://github.com/Grecil/JumpBag/blob/main/docs/tester-report.md) into your agent at the end of a session. Criticism helps most.

## 0.1.0-beta.3

This version fixes the problems that two reviews of the whole program found. It also fixes problems that came up in tests on a PC in daily use and in a virtual machine. If you have an earlier beta, please update before you use `jumpbag rollback` again. In the earlier betas it could change more than it should.

**To install or update:** download the zip for your PC, unzip it, and run `.\jumpbag.exe setup` from a normal terminal. Setup keeps your settings, the list of changes and their undo. If you installed the watcher, also run `jumpbag setup --service` from an admin terminal. The [README](https://github.com/Grecil/JumpBag#install) has the details.

### Checkpoints and rollback

- **Rolling back the boot configuration could leave it different from before.** Windows' own import command adds entries again and changes their order. Now rollback puts back only the entries that changed, one by one.
- **After an update, `diff` listed hundreds of changes that nobody made, and rollback offered to put them back.** Windows, Defender, drivers and apps write new paths and versions when they update. Putting the old ones back can break them. Now `diff` leaves most of them out, and names the rest as something rollback leaves alone. On our test PC, a checkpoint from two weeks earlier went from 478 lines to 57, and from 392 changes to put back to 11.
- **Rollback could delete a scheduled task that was there all along.** If a task or folder couldn't be read, JumpBag took it for added or removed. Now it leaves it out.
- **Rollback could put back settings that point at files that are gone.** Services, drivers and filters without their file now stay out. A program that updated itself keeps its new paths.
- If you changed a file after the checkpoint and there's no copy of it, rollback now moves your version aside first. It used to overwrite it.
- Commands that Windows runs once (`RunOnce`) and file renames that wait for a restart are never put back.
- `diff` tells you when Windows was updated after the checkpoint.
- Rollback always showed what it would put back, and asked first. Now it also marks filter drivers and Defender exclusions as risky, and says what can go wrong.
- Registry values of every type and size are saved. One that can't be read no longer stops the checkpoint.
- `capture` accepts `HKCR` keys and your own key in `HKU`. It tells you when a target isn't there or can't be saved.
- `diff` and `rollback` accept a checkpoint name with spaces. Checkpoints of a folder and a file inside it now work.

### Actions and undo

- **`jumpbag exec` ran some risky commands without a warning.** Now it also asks first when a command deletes restore points, backups or a WSL distro, or turns off BitLocker. It checks the settings in a `.reg` file before an import, and the files that `Get-ChildItem` pipes to `Remove-Item`. It understands shortened PowerShell parameters too. A command that deletes or replaces a registry key with a protected key inside it counts as risky. JumpBag still can't recognize every risky command, and the docs now say so. Keep your AI client's permission prompt on.
- **A failed rollback could leave you stuck.** You can now undo that change again. If a power loss damaged a record, `jumpbag journal resolve` sets it aside.
- **`network.dns.servers.set` failed with some lists of servers.** It failed when a list held both IPv4 and IPv6 servers. It also failed when you set only IPv4 servers on an adapter with its own IPv6 servers.
- Undo of a boot change now suspends BitLocker for the next restart, so Windows doesn't ask for the recovery key.
- Clearing Maven's download folder is now an action of its own that asks first, because the folder also holds packages that you built. `storage.app-cache.clear` keeps Spotify's offline songs and the sign-ins of Steam and Epic.
- `repair.sfc` reports success only when the scan really ran. The Windows Update reset always starts the update services again.
- You can turn off Remote Desktop without a network connection. If a policy controls Remote Desktop, the actions now tell you and stop.
- A driver backup can be undone on a later day. The pause date for updates is right in every region. Delayed start of a service is kept.
- A WSL distro on a drive that's unplugged or locked no longer counts as deleted.
- A change to `.wslconfig` now works when a section or a setting is there twice.
- `jumpbag pack validate` reports `Add-Type` in a pack's script, because it can't work in a release. The guide for pack authors said that it could.
- Registry actions can change a key's default value. Undo puts back values of unusual types and sizes too.
- When JumpBag saves a file, the new version is on the disk before it replaces the old one. If the power fails, one of the two is left.

### Reports

- **Turned-off network adapters were missing from the report.** The question that JumpBag asked Windows had a mistake in it, so it failed on every PC. Both earlier versions have this bug.
- **A VPN, a network with a proxy, or encrypted DNS was reported as broken.** The network diagnosis now knows these, and suggests no fix for them.
- The startup report could fail if a program changed its scheduled tasks while JumpBag read them. Now JumpBag reads them again.
- One blue screen now counts once. The maker of every driver is looked up.
- The checkup shows which protections are off, and lists what it couldn't check.
- A startup program in a folder with spaces no longer counts as missing. The same goes for a program on a drive that isn't connected.
- JumpBag calls a driver in Windows' store newer only when Windows would choose it. The advice names the step that works.
- File problems that a later repair fixed no longer show up. The last Windows update is found in every display language.
- JumpBag says "this PC has no administrator account" and similar things only when it could read the accounts.
- The speed test gives a result on a slow line.
- The report no longer lists network adapters that aren't plugged in.
- JumpBag says when something is a guess. Examples are cache folders that it knows only by name, and kernel memory that grew between two samples.
- `query_cim` warns about `Win32_Product`. A query for it makes Windows check every installed program, and can repair some.
- The tools that can go online now say so to your AI client.
- `jumpbag snapshot --redact` also hides addresses, account names and IDs. The docs say what it can't hide.

### Sessions, setup and recipes

- **The watcher service could write to another account's folder.** Any account on the PC could put its own folder or link where the service keeps its data, before the service first started. Now the service moves that aside and makes its own. This affects you only if you installed the watcher (`jumpbag setup --service`).
- An admin session that can't start now says why at once. It used to wait for three minutes.
- Two commands that start at the same moment in a session no longer stop each other. If the session can't accept a command from a script that Git Bash runs, it tells you what to do.
- If one file is locked, setup skips only the part that needs it. It keeps the options that you added to JumpBag's entry in an AI client. Setup always kept a copy of a client's settings file. Now it tells you where the copy is, and keeps an extra one with the date if the change removes comments.
- **If you use a recipe from the internet, run `jumpbag recipe show` for it again after the update.** Every address now has a folder of its own, so JumpBag doesn't find the copy that an earlier version made.
- `jumpbag recipe show` shows hidden characters in a recipe. A recipe step without a value for a setting is refused.
- The tray app no longer leaks memory each time it shows its list of findings.

### Docs

- The docs now list [all the test traffic](https://github.com/Grecil/JumpBag/blob/main/docs/network.md#tools-and-commands) that a network check sends, and where it goes. They used to name one web request.
- The skill's playbooks had some wrong commands. They now also say what you can lose, for example with a password reset or a WSL disk set to shrink by itself.

### Removed

- The Claude Code plugin files. `jumpbag setup` already does what they did.

### Before you install

- **Your AI provider sees what the tools read.** Nothing is masked. It can include user names, Wi-Fi names, and secrets stored in environment variables or the registry. JumpBag itself has no telemetry.
- **The programs aren't code-signed yet.** SmartScreen or your antivirus may warn you. With Smart App Control on, Windows won't start them. Some versions of Windows can't turn Smart App Control on again without a reinstall.
- **Undo has limits.** It can't bring back a wiped disk, or deleted data that has no copy. See the [accepted risks](https://github.com/Grecil/JumpBag/blob/main/docs/SAFETY.md#accepted-risks).
- **Keep your AI client's permission prompt on** for `jumpbag exec`, `jumpbag run` and `jumpbag rollback`. That's where you approve changes.

### Known issues

- **The ARM64 version is untested.** It hasn't run on an ARM PC yet. If you try it, tell us how it went.
- **You may see more than one UAC prompt.** An admin session belongs to the agent process that opened it. Some apps restart that process between messages, which ends the session early. We saw this in T3 Code.
- **Rollback can't restore every Defender setting.** Windows refuses some, and rollback names them. To set one yourself, use `Set-MpPreference` in an admin terminal.
- **`get_repair_status` can miss failed updates.** It reads only one of the two logs where Windows records them.
- **`get_activity` counts JumpBag's own work.** Right after a checkup, the processor looks busier than it is.
- **JumpBag doesn't tell you about new versions.**

### Tell us how it went

Paste the [tester prompt](https://github.com/Grecil/JumpBag/blob/main/docs/tester-report.md) into your agent at the end of a session. Criticism helps most.

## 0.1.0-beta.2

This version fixes 12 bugs in 0.1.0-beta.1. Nothing else changed, apart from clearer docs. If you have beta.1, please update.

**To install or update:** download the zip for your PC, unzip it, and run `.\jumpbag.exe setup` from a normal terminal. Setup keeps your settings, the list of changes and their undo. The [README](https://github.com/Grecil/JumpBag#install) has the details.

### Fixed

- **Three boot actions never ran.** `boot.default.set`, `boot.hypervisor.set` and `boot.test-signing.set` stopped at their first check.
- **Turning on hibernation set off the safety stop** on a PC that can't hibernate, and that blocked every later change. Now it says that the PC can't hibernate, and changes nothing.
- **Some driver rollbacks set off the safety stop.** If a newer driver was on the PC but not in use, the rollback installed that one. Now it refuses, and `jumpbag drivers fix` tells you to restart instead.
- **`jumpbag journal` crashed** after a boot change was kept, until the next restart. It read the boot trial's own file as a change. Now it skips that file.
- **Taking ownership missed some files and still reported success.** It missed files that don't inherit their folder's permissions, and files that administrators can't open. Now it takes every item and checks every item.
- **Changing a Windows feature twice before a restart** showed DISM's "Error: 50". Now it tells you to restart first.
- **Moving a WSL distro failed if the distro had just been running**, with "ERROR_SHARING_VIOLATION". WSL keeps the disk open for about a minute after a distro stops. If no other distro is running, JumpBag now shuts WSL down, which frees the disk at once. Otherwise the move waits up to 90 seconds, then tells you that another distro keeps WSL running.
- **`wsl.update` failed on a PC without WSL**, and the journal recorded it as a change that couldn't be rolled back. Now it tells you to run `wsl --install`, and changes nothing.
- **JumpBag could run another folder's scripts.** If you started it inside a folder that looked like its source code, it used the action scripts there. A release now always uses its own.
- `jumpbag boot status` said that a boot change "was kept" even after you undid it. Now it says only that nothing is waiting, and that the trial's copy of the boot entry goes at the next start.
- If you answered No to "Keep these display settings?", JumpBag reported a check that "still failed 15 s after the change". Now it says that the change wasn't kept.
- `SHA256SUMS.txt` has Unix line endings, so `sha256sum -c` can check the downloads.

### Before you install

- **Your AI provider sees what the tools read.** Nothing is masked. It can include user names, Wi-Fi names, and secrets stored in environment variables or the registry. JumpBag itself has no telemetry.
- **The programs aren't code-signed yet.** SmartScreen or your antivirus may warn you. With Smart App Control on, Windows won't start them. Some versions of Windows can't turn Smart App Control on again without a reinstall.
- **Undo has limits.** It can't bring back a wiped disk, or deleted data that has no copy. See the [accepted risks](https://github.com/Grecil/JumpBag/blob/main/docs/SAFETY.md#accepted-risks).
- **Keep your AI client's permission prompt on** for `jumpbag exec`, `jumpbag run` and `jumpbag rollback`. That's where you approve changes.

### Known issues

- **The ARM64 version is untested.** It hasn't run on an ARM PC yet. If you try it, tell us how it went.
- **You may see more than one UAC prompt.** An admin session belongs to the agent process that opened it. Some apps restart that process between messages, which ends the session early. We saw this in T3 Code.
- **Rollback can't restore every Defender setting.** Windows refuses some, and rollback names them. To set one yourself, use `Set-MpPreference` in an admin terminal.
- **`get_repair_status` can miss failed updates.** It reads only one of the two logs where Windows records them.
- **`get_activity` counts JumpBag's own work.** Right after a checkup, the processor looks busier than it is.
- **JumpBag doesn't tell you about new versions.**

### Tell us how it went

Paste the [tester prompt](https://github.com/Grecil/JumpBag/blob/main/docs/tester-report.md) into your agent at the end of a session. Criticism helps most.

## 0.1.0-beta.1

The first version, for testers. JumpBag gives your AI agent 43 MCP tools, most of them for finding the cause of a problem, and 116 actions that change things. Most actions can be undone with one command.

**To install:** download the zip for your PC, unzip it, and run `.\jumpbag.exe setup` from a normal terminal. To uninstall, run `jumpbag setup --remove`. The [README](https://github.com/Grecil/JumpBag#install) has the details.

### Before you install

- **Your AI provider sees what the tools read.** Nothing is masked. It can include user names, email addresses, Wi-Fi names, hardware addresses, and secrets stored in environment variables or the registry. JumpBag itself has no telemetry.
- **The programs aren't code-signed yet.** SmartScreen or your antivirus may warn you. With Smart App Control on, Windows won't start them. Some versions of Windows can't turn Smart App Control on again without a reinstall.
- **Back up what you can't lose.** Undo can't bring back a wiped disk, or deleted data that has no copy. See the [accepted risks](https://github.com/Grecil/JumpBag/blob/main/docs/SAFETY.md#accepted-risks).
- **Keep your AI client's permission prompt on** for `jumpbag exec`, `jumpbag run` and `jumpbag rollback`. That's where you approve changes.

### Known issues

- **The ARM64 version is untested.** The `win-arm64` zip is built the same way as the x64 one, but it hasn't run on an ARM PC yet. If you try it, tell us how it went.
- **You may see more than one UAC prompt.** An admin session belongs to the agent process that opened it. Some apps restart that process between messages, which ends the session early. We saw this in T3 Code.
- **Rollback can't restore every Defender setting.** Windows refuses some, such as automatic sample submission. Rollback names the ones it couldn't restore. To set one yourself, use `Set-MpPreference` in an admin terminal.
- **JumpBag doesn't tell you about new versions.** To update, download the new zip and run its `setup`.

### Tell us how it went

Paste the [tester prompt](https://github.com/Grecil/JumpBag/blob/main/docs/tester-report.md) into your agent at the end of a session. Criticism helps most.

### What's in it

- **39 read-only MCP tools.** They cover the whole PC:
  - A quick check of everything (`get_checkup`), a system overview, disk space, startup, boot, memory and current activity.
  - Crashes, hardware health, repair status, devices and drivers.
  - Network diagnosis, Wi-Fi, benchmarks and connections.
  - Displays, audio, cameras, Bluetooth, printers and power.
  - WSL, developer tools, sharing, accounts, permissions, policies and everyday settings.
  - Any event log, registry key or WMI class, with `query_event_log`, `query_registry` and `query_cim`.
- **4 MCP tools for admin work:** `start_session`, `end_session`, `session_status` and `exec`.
- **116 actions in 28 packs, run with the `jumpbag` command.** Each action that can be undone saves the old state, makes the change, and checks it. If the check fails, it rolls back. `jumpbag undo` and `jumpbag undo --since` put changes back later.
- **Admin sessions.** `jumpbag session start` shows one UAC prompt. The session lasts 2 hours by default and 12 at most, and serves only the agent that started it. `jumpbag exec` runs commands with admin rights and records each one.
- **Checkpoints, diff and rollback** for changes made outside JumpBag's actions. They cover:
  - the registry keys where tweaks live
  - services, power plans and scheduled tasks
  - the hosts file and startup files
  - the boot configuration, optional features, apps and Defender exclusions
  
  Every session starts with a checkpoint. `jumpbag capture` saves a single item.
- **Warnings instead of refusals.** A plan names each hazard and the way back, and waits for your yes. Hazards include boot settings, protections, sign-in, core services, drivers, Windows' own files and wiping a disk.
- **A disk drill-down** (`get_folder_usage`, `jumpbag disk`). One scan finds the folders and files that take the space. It labels each one: Windows, an app, a cache, rebuildable, a repository, yours, or another account's. It also marks app data that an uninstalled app probably left.
- **Cleanup actions.** `storage.files.recycle` sends one item to the Recycle Bin, and undo puts it back. `storage.files.delete` deletes for good. `storage.app-cache.clear` clears the caches of 20 apps.
- **Boot changes tried once.** Turning the hypervisor on or off, and test signing, go on a copy of the boot entry first. BitLocker is suspended for that one restart.
- **Actions for protected settings:**
  - the boot menu's timeout and default system
  - Defender exclusions, and a timed pause of real-time protection
  - Winlogon, Image File Execution Options and AppInit_DLLs, where malware hides
  - the UAC level, automatic updates, and the ownership of a protected registry key
- **Recipes.** `jumpbag recipe export` writes the settings you changed to a file you can keep in git. `show` prints everything it runs, `drift` lists what no longer matches, and `apply` runs what isn't in place.
- **Offline fixers:** `jumpbag network fix`, `jumpbag repair fix` and `jumpbag drivers fix`.
- **A dead-man's switch** for network and display changes. If you lose the connection or can't see the screen, the change is reverted.
- **A background watcher and a tray icon.** Both are off unless you ask (`jumpbag setup --service`, `--tray`).
- **Setup.** `jumpbag setup` installs the release in its own folder and checks that the MCP server answers. Then it connects JumpBag to every AI client it finds: Claude Code, the Claude app, Cursor, VS Code and Codex. `skill/install.ps1` does the same from source.
- **`jumpbag snapshot --redact`** masks names and addresses, for output you want to post in public.
