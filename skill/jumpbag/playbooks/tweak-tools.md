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
5. **Diff:** `jumpbag diff before-<tool>`. Summarise it by area in plain words ("12 privacy settings, 6 scheduled tasks turned off, 2 services set to manual, 16 Store apps removed"). Quote anything the user didn't expect.
6. **The user decides:** keep it all; roll back everything (`jumpbag rollback before-<tool>`, then `--yes` after a yes); or roll back some areas (`--area services,tasks`). Area names are the ones diff prints. If they keep all or some of it, take a second checkpoint, `jumpbag checkpoint after-<tool>`, for after Windows updates (below).
7. **Diff again after a rollback.** Read what rollback lists under "Still different from the checkpoint" and "Not put back", not only the exit code. It exits 1 when something it tried to put back failed or still differs, for example because Windows changed it again or Defender refused the write. In the clean test PC that happened in every run, even with no tool run. "Not put back" items (a device installed since, removed apps) don't change the exit code, so tell the user about them either way. The output names "The state before this rollback is checkpoint <id>": `jumpbag rollback <id>` undoes the rollback itself.

## What each tool does under a checkpoint

All three were tested in a clean Windows 11 virtual machine with Defender and Tamper Protection on; WinUtil and Win11Debloat in Windows Sandbox too.

| Tool | Version tested | What diff listed | What rollback can't put back |
| --- | --- | --- | --- |
| WinUtil, Standard preset | 26.11.13 | Privacy and taskbar settings, telemetry policies, 7 services, a PowerShell telemetry variable, speech and typing privacy, System Restore frequency, offline maps, and Defender's automatic sample submission (`SubmitSamplesConsent` 1 to 2). Everything else listed was put back. | Defender's sample submission: Defender guards its settings, so rollback's write is refused and it exits 1. Before the run, note `(Get-MpPreference).SubmitSamplesConsent`; afterwards `Set-MpPreference -SubmitSamplesConsent <that value>` puts it back (checked with Tamper Protection on). Also the restore point it makes (left as "a device installed since", harmless) and the files its Disk Cleanup deleted; Disk Cleanup can keep running for minutes after WinUtil says it's done. Its folder-view reset isn't shown: diff treats folder views as noise. |
| Win11Debloat, defaults | 2026.10.30 | Edge, Copilot, AI and telemetry policies, Explorer and Start settings, suggestions and ads, 6 scheduled tasks off, 1 service, Teams' firewall rules. It removes Store apps for all users (16 in the latest run), and diff lists each one. | Every removed Store app: none came back. Reinstall from the Store or with winget. Also: a locked file it puts in the Store's folder to stop search suggestions, and its settings for new accounts (the default user), which aren't saved. |
| Sophia Script, 105 preset functions | 8.1.0 | Explorer, cleanup and feature settings, policies (including UAC prompting), DNS (1.1.1.1), High performance plan and hibernation off, services, a firewall rule, its own tasks, environment variables, Windows Update options, recommended troubleshooting, .cab/.msi menu items. All of these were put back. Checked after a restart and a Group Policy refresh, its policies, UAC prompting, DNS, power plan, services, tasks, menu items, troubleshooting and Windows Update options stayed back: rollback sets its Group Policy files aside, so Windows doesn't re-apply its policies. The default terminal stays Windows Terminal, as on any Windows 11. | Defender's PUA and Network Protection (Defender guards its settings: `Set-MpPreference -PUAProtection 0 -EnableNetworkProtection 0`), the .NET Desktop Runtimes and Visual C++ redistributables it installs (uninstall with winget if unwanted), reserved storage it turns off (`Set-WindowsReservedStorageState -State Enabled`), its restore point, and leftover inert files (its task scripts, its notification name). |
| O&O ShutUp10++, privacy.sexy, others | Not tested | Not measured. Read the diff with the user. | Expect the same gaps as above: removed apps, deleted files, installed programs and Defender settings stay. |

Sophia won't run in Windows Sandbox (it needs Defender). It reads its minimum Windows version from the internet and refuses an older build, but turns on Microsoft Update and starts update scans before it refuses. The runs above bypassed that live check, pointing it at its release's own minimum, because it refused the test VM's Insider build.

## Gaps to know

- **Store apps.** Rollback re-registers a removed Store app only while its files are still on the disk. A debloater removes them for all users, files and all: reinstall from the Store or with winget.
- **What a tool installs stays installed**, and files it deletes stay deleted. Rollback doesn't uninstall or restore them.
- **Settings for new accounts** (the default user profile) aren't saved.
- **ViVeTool:** its feature overrides are listed and put back. Its feature subscriptions are treated as Windows' own bookkeeping and left out.
- **On a fresh account**, a tool's setting inside a Store app's file-type entry that Windows registers after the checkpoint isn't seen.
- **Firewall:** if Windows added rules for Store apps since the checkpoint, rollback writes the saved rules back and they apply after a restart. Rollback says so: ask the user to restart.
- **Secure Boot updates:** rollback never changes Windows' Secure Boot update requests (`SecureBoot\AvailableUpdates`): diff shows a request made since, but Windows makes them itself too, so rollback neither cancels one nor asks again for one already finished. It leaves Windows' own SBAT record alone too. The exception is a by-hand opt-out (`OptOut` under `SecureBoot\SBAT`) set since the checkpoint: rollback undoes it, and if the whole `SBAT` key is new since then, it removes the key with Windows' record in it.

## A new PC

In its first hour Windows sets up Store apps for the new account, OneDrive runs its first setup, and Edge updates. JumpBag leaves out Windows setting up its own Store apps (one note says how many were registered) and doesn't strip them on rollback. The rest still shows: in a clean PC with nothing run, diff listed 148 changes in 5 minutes, mostly OneDrive's first run (startup entries, tasks, file types). Rollback would undo OneDrive's setup on the new account. Take the checkpoint after Windows and OneDrive have settled.

## After a Windows update

A diff against `before-<tool>` can't show what an update turned back: a setting the update reset now matches that checkpoint, so it drops out. Use the `after-<tool>` checkpoint from step 6 instead.

- **Check it still exists:** `jumpbag checkpoint list`. JumpBag keeps the newest 20 checkpoints, and session starts and recipe applies take their own, so it can be pruned. If it's gone, run the tool again.
- `jumpbag diff after-<tool>` shows what the update changed, including what it turned back on.
- **Running the tool again is often the narrower fix.** Rolling back an area to `after-<tool>` reverts everything in that area since then: the update's other changes, the user's own changes, and the settings of programs installed since (their services, tasks and startup entries), which can break those programs. If the user prefers it, show `jumpbag diff after-<tool> --area <areas>` first, say what else would be reverted, and run `jumpbag rollback after-<tool> --area <areas> --yes` only after a yes.
