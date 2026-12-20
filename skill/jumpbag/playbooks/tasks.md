<!-- Use for: Scheduled tasks, Windows' cron - running a script every night, every few minutes, at startup or at sign-in, listing and removing tasks, and finding out why a task didn't run or ran wrong. Use when the user wants to schedule something, asks for cron or crontab on Windows, or says a scheduled task never runs, stops early or opens a window. -->

# Scheduled tasks (cron on Windows)

There's no pack: create tasks with PowerShell's ScheduledTasks cmdlets or `schtasks`, from what the user describes. The work is in the defaults below, which make a task that was created fine quietly never run.

## Rules

- **Checkpoint first.** `jumpbag checkpoint <name>` before creating tasks, or `jumpbag capture task:<path>` before changing or deleting one. Checkpoints save every task's definition and whether it's on, so `jumpbag diff` lists what you added and `jumpbag rollback` removes or restores it.
- **Put the user's tasks in their own folder**, such as `\Jobs\`, so they're easy to list and never mixed with Windows' own (`\Microsoft\Windows\`). Don't use `\JumpBag\`: JumpBag's own tasks live there.
- **Put the command in a script file** and have the task run the script. Long command lines with nested quotes break, and a script can log its own output.
- **Use the PowerShell cmdlets for anything beyond the simplest task.** `schtasks /create` can't set the working directory or the power and battery conditions.
- **Admin rights:** a task that runs as the user, only while they're signed in, needs none. Running as SYSTEM, with highest privileges, as another account, or while signed out usually needs the session: `jumpbag exec --ps "..."`. A script that a task runs as SYSTEM or elevated must be in a folder that only administrators can write to, such as one under `C:\Program Files`. A folder made directly under `C:\` isn't one: other accounts can change what's in it.
- **Never handle the user's password.** A task that runs while signed out as the user with network access needs their password stored with it. Have the user enter it themselves in Task Scheduler (task, Properties, "Run whether user is logged on or not") or run the command in their own terminal. Offer S4U or SYSTEM first (see below).

## Defaults that bite

Checked on Windows 11 with `New-ScheduledTaskSettingsSet`:

| Default | What goes wrong | Set instead |
| --- | --- | --- |
| Start only on AC power | On a laptop on battery the task never starts | `-AllowStartIfOnBatteries` |
| Stop if the computer switches to battery | Unplugging kills a running job | `-DontStopIfGoingOnBatteries` |
| No catch-up for missed runs | A nightly job on a laptop that sleeps at night never runs | `-StartWhenAvailable` (runs as soon as it can after a missed time) |
| Doesn't wake the PC | Same, on a sleeping desktop | `-WakeToRun`, which also needs wake timers allowed (see [power](power.md)) |
| Stopped after 72 hours | Long jobs are killed | `-ExecutionTimeLimit (New-TimeSpan -Hours 0)` for no limit, or a sensible one |
| A new run is skipped while one is still going | Unlike cron, runs don't overlap; a hung run blocks every later one | `-MultipleInstances Parallel` or `Queue` if overlap is wanted; otherwise set a time limit |
| Working folder is `C:\Windows\System32` | Relative paths in the script break, or it writes files into System32 | `New-ScheduledTaskAction -WorkingDirectory` |
| Output is thrown away | Cron mails output; Windows keeps nothing | The script writes a log (`*>> "$env:LOCALAPPDATA\Jobs\backup.log"`, or `Start-Transcript`) |
| Task history is off | "Did it run?" has no event log | Read `Get-ScheduledTaskInfo` (below), or turn history on |

## Who the task runs as

| Choice | Runs when | Network shares | Window | Password |
| --- | --- | --- | --- | --- |
| The user, only when signed in (the default) | Signed in | Yes | Opens a console window (`-WindowStyle Hidden` still flashes) | None |
| The user, S4U (`New-ScheduledTaskPrincipal -LogonType S4U`) | Signed in or not | No | None | None |
| The user, with a stored password | Signed in or not | Yes | None | The user enters it |
| SYSTEM (`-UserId SYSTEM`) | Always | As the computer account only | None | None |

For "at startup" (cron's `@reboot`), the trigger fires before anyone signs in, so it needs S4U, a stored password or SYSTEM. "At sign-in" (`-AtLogOn`) runs as the user.

## Creating one

```powershell
$jobs     = "$env:USERPROFILE\Jobs"
$action   = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -ExecutionPolicy Bypass -File `"$jobs\backup.ps1`"" -WorkingDirectory $jobs
$trigger  = New-ScheduledTaskTrigger -Daily -At 2am
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Hours 2)
Register-ScheduledTask -TaskPath '\Jobs\' -TaskName 'backup' -Action $action -Trigger $trigger -Settings $settings -Description 'Nightly backup of Documents'
```

Use `pwsh.exe` instead when the script needs PowerShell 7 and it's installed. `-ExecutionPolicy Bypass` is there because Windows doesn't run scripts by default.

| The user says | Trigger |
| --- | --- |
| every day at 2 | `New-ScheduledTaskTrigger -Daily -At 2am` |
| weekdays at 9 | `New-ScheduledTaskTrigger -Weekly -DaysOfWeek Monday,Tuesday,Wednesday,Thursday,Friday -At 9am` |
| every 15 minutes | `schtasks /create /sc minute /mo 15 ...`, or a `-Once` trigger with `-RepetitionInterval (New-TimeSpan -Minutes 15)` |
| the 1st of every month | `schtasks /create /sc monthly /d 1 ...` (the cmdlets have no monthly trigger) |
| when I sign in | `New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME` |
| when the PC starts | `New-ScheduledTaskTrigger -AtStartup` (with S4U, a password or SYSTEM) |
| when something happens (an event, unlocking the PC) | `schtasks /create /sc onevent /ec <log> /mo "<XPath>" ...`, or a task XML (`Register-ScheduledTask -Xml`) |

After creating it, run it once (`Start-ScheduledTask -TaskPath '\Jobs\' -TaskName 'backup'`), then check the result and the log before calling it done.

## Listing, changing, removing

- `crontab -l`: `Get-ScheduledTask -TaskPath '\Jobs\' | Get-ScheduledTaskInfo` (name, last run, result, next run, missed runs).
- Change: `Set-ScheduledTask` with a new action, trigger or settings, after `jumpbag capture task:\Jobs\backup`.
- Turn off or on: `Disable-ScheduledTask`, `Enable-ScheduledTask`.
- Remove: `Unregister-ScheduledTask -TaskPath '\Jobs\' -TaskName 'backup' -Confirm:$false`, after a capture or checkpoint.
- Apps' tasks that run at boot or sign-in also show in `get_startup_items`, which flags ones whose program no longer exists; `get_power_status` lists tasks that can wake the PC.

## Why didn't it run?

1. `Get-ScheduledTaskInfo`: `LastRunTime`, `LastTaskResult`, `NumberOfMissedRuns`, `NextRunTime`.
2. `Get-ScheduledTask ... | Select-Object -ExpandProperty Settings`: the battery conditions, `StartWhenAvailable`, the time limit.
3. Read the result:

| LastTaskResult | Meaning |
| --- | --- |
| `0` | It ran and the program said it succeeded. If nothing happened, check the script's log and working folder |
| `1` (0x1) or another small number | The program's own exit code: the script failed, or the path or arguments are wrong. Run the same command by hand as the same account |
| `267009` (0x41301) | It's running now (or hung; see the multiple-instances row above) |
| `267011` (0x41303) | It has never run: the trigger hasn't fired, or the conditions (power, idle, network) were never met |
| `267014` (0x41306) | It was stopped: by the user, or by the time limit |
| `2147943726` (0x8007052E) | The stored password is wrong or expired: the user re-enters it |
| `2147942667` (0x8007010B) | The working folder doesn't exist or is quoted wrongly |

4. For history, turn the log on (admin, and it's a setting to mention since it stays on): `wevtutil sl Microsoft-Windows-TaskScheduler/Operational /e:true`. Then `query_event_log` on that log: 100 started, 102 finished, 201 the action finished (with its result code), 101 and 203 failed to start, 322 skipped because a run was still going.

## Real cron instead

If the user wants crontab itself, WSL with systemd runs cron, but only while the WSL VM is up; it stops when idle, so jobs are missed. A Windows task that runs `wsl -d <distro> -- <command>` on the schedule is more reliable. See [wsl](wsl.md).
