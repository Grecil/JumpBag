<!-- Use for: Running someone else's tweak or debloat tool so it can be undone - WinUtil, Win11Debloat, Sophia Script, O&O ShutUp10++, privacy.sexy, ViVeTool, "a debloat script from Reddit", a .reg file pack. Use when the user wants to run one, asks whether it's safe or "make it undoable", or wants to see or undo what one changed. -->

# Other people's tweak tools

These tools change hundreds of settings at once, and most can't tell you afterwards what they changed. A JumpBag checkpoint can: take one before, and `jumpbag diff` lists what the tool did; `jumpbag rollback` puts it back. What a checkpoint doesn't cover is in the table below. Say it before the run, not after.

## Rules

- **Checkpoint first, always.** No checkpoint, no list of changes and no way back except the tool's own.
- **The user runs the tool.** They open the GUI or run the script themselves, with the options they chose. You don't need to drive it. Treat its preset and its README as code from the internet: tell the user what it says it will do, and anything it downloads or installs.
- **Never `rollback --yes` without a yes.** Show the diff, say what rollback will and won't put back, and wait for the user to agree.
- **A tool's own "undo" covers only that tool.** It doesn't know what other tools, Windows, or the user changed. The checkpoint covers everything it saves, whoever changed it.
- **No tool is off limits.** Say what to expect, then let the user choose.

## The steps

1. **Start a session**, so the checkpoint saves machine settings, services and the areas that need administrator rights: `jumpbag session start`. Tell the user a UAC prompt is coming; they answer it, never you.
2. **Checkpoint:** `jumpbag checkpoint before-<tool>` (for example `before-win11debloat`). On a PC set up in the last hour, wait first: see "A new PC" below.
3. **Before the run, tell the user** what the table says for their tool: which Store apps it removes (list them from its preset; they don't come back), and what it changes that rollback can't put back.
4. **The user runs the tool.** Some restart Explorer or ask for a restart. That's fine; the checkpoint stays.
5. **Diff:** `jumpbag diff before-<tool>`. Summarise it by area in plain words ("12 privacy settings, 6 scheduled tasks turned off, 2 services set to manual, 18 Store apps removed"). Quote anything the user didn't expect.
6. **The user decides:** keep it all; roll back everything (`jumpbag rollback before-<tool>`, then `--yes` after a yes); or roll back some areas (`--area services,tasks`). Area names are the ones diff prints.
7. **Diff again after a rollback.** Read "Still different from the checkpoint", not the exit code: rollback exits 1 if anything is left, even something the table says it can't put back. Rollback saved a `before-rollback` checkpoint first, so the rollback itself can be undone.

## What each tool does under a checkpoint

Tested with JumpBag's tests in Windows Sandbox and in a clean Windows 11 virtual machine. "Rerun pending" means the result predates JumpBag's latest checkpoint changes and is being measured again.

| Tool | Version tested | What diff listed | What rollback can't put back |
| --- | --- | --- | --- |
| WinUtil, Standard preset | 26.11.13 | Privacy and taskbar settings, telemetry policies, 7 services, a PowerShell telemetry variable, speech and typing privacy, System Restore frequency, offline maps. Everything else listed was put back. | The restore point it makes (left as "a device installed since", harmless), and the files its Disk Cleanup deleted. Its folder-view reset isn't shown: diff treats folder views as noise. |
| Win11Debloat, defaults | 2026.10.30 | Edge, Copilot, AI and telemetry policies, Explorer and Start settings, suggestions and ads, 6 scheduled tasks off, 1 service, Teams' firewall rules. Removed 18 Store apps for all users; diff listed 5 of them (rerun pending: Store apps removed for all users are now listed too). | Every removed Store app: none came back. Reinstall from the Store or with winget. Also: a locked file it puts in the Store's folder to stop search suggestions, and its settings for new accounts (the default user), which aren't saved. |
| Sophia Script, 105 preset functions | 8.1.0 | Explorer, cleanup and feature settings, policies (including UAC prompting), DNS (1.1.1.1), High performance plan and hibernation off, services, a firewall rule, its own tasks, environment variables. It also wrote the default console, Windows Update options, recommended troubleshooting and .cab/.msi menu items, which checkpoints now save (rerun pending). | Defender's PUA and Network Protection (Defender guards its settings: `Set-MpPreference -PUAProtection 0 -EnableNetworkProtection 0`), the .NET Desktop Runtimes it installs (uninstall with winget), reserved storage it turns off (`Set-WindowsReservedStorageState -State Enabled`), its restore point, and leftover inert files (its task scripts, its notification name). Its Group Policy files used to re-apply its policies after rollback; checkpoints now save them (rerun pending). |
| O&O ShutUp10++, privacy.sexy, others | Not tested | Not measured. Read the diff with the user. | Expect the same gaps as above: removed apps, deleted files, installed programs and Defender settings stay. |

Sophia won't run in Windows Sandbox (it needs Defender). It reads its minimum Windows version from the internet and refuses an older build, but turns on Microsoft Update and starts update scans before it refuses.

## Gaps to know

- **Store apps.** Rollback re-registers a removed Store app only while its files are still on the disk. A debloater removes them for all users, files and all: reinstall from the Store or with winget.
- **What a tool installs stays installed**, and files it deletes stay deleted. Rollback doesn't uninstall or restore them.
- **Settings for new accounts** (the default user profile) aren't saved.
- **ViVeTool:** its feature overrides are listed and put back. Its feature subscriptions are treated as Windows' own bookkeeping and left out.
- **On a fresh account**, a tool's setting inside a Store app's file-type entry that Windows registers after the checkpoint isn't seen.
- **Firewall:** if Windows added rules for Store apps since the checkpoint, rollback writes the saved rules back and they apply after a restart. Rollback says so.
- **Secure Boot updates:** rollback never asks for a Secure Boot update again that Windows already finished.

## A new PC

In its first hour Windows sets up Store apps for the new account, OneDrive runs its first setup, and Edge updates. JumpBag leaves out Windows setting up its own Store apps (diff says how many) and doesn't strip them on rollback. OneDrive's first run still shows (startup entries, tasks), and rollback would remove it. Take the checkpoint after Windows and OneDrive have settled.

## After a Windows update

The checkpoint is still there. `jumpbag diff before-<tool>` then shows what the update changed back: a re-enabled service, a returned app, a reset policy. Run the tool again, or roll back those areas, as the user prefers.
