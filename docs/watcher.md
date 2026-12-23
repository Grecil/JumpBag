# The watcher

The watcher reads Windows' event logs and explains what it finds. It needs no model, and it doesn't poll. Between matching events nothing runs, so it uses almost no CPU.

It's off unless you ask for it:

| To | Run |
| --- | --- |
| Install it | `jumpbag setup --service`, from an admin terminal |
| Read what it found | `jumpbag findings`, or the `get_watcher_findings` tool |
| Read the logs once, without the service | `jumpbag watcher scan`, or `get_watcher_findings` with `scan_history=true` |
| Remove only the watcher | `jumpbag setup --remove --service`, from an admin terminal |

## Built-in rules

| Rule | Events |
| --- | --- |
| `startup.boot-regression` | Diagnostics-Performance 100-110 |
| `repair.unexpected-shutdown` | Kernel-Power 41 |
| `repair.blue-screen` (critical) | WER-SystemErrorReporting 1001 |
| `repair.disk-errors` (critical) | disk 7, 51, 153. It skips 51 from a virtual disk, or from one that isn't connected any more: starting a VM can write those |
| `repair.ntfs-corruption` | Ntfs 55 |
| `repair.hardware-error-fatal` (critical) | WHEA-Logger 18 |
| `repair.hardware-errors-corrected` | WHEA-Logger 17, 19, 47, at 20 a day |
| `repair.update-failures` | WindowsUpdateClient 20, at two a week. It skips 0x80073D02, a Store app that was open, because the Store tries again |
| `services.service-crashes` | Service Control Manager 7031, 7034, at three a day |
| `drivers.graphics-reset` | Display 4101, at two a week |
| `drivers.nvidia-errors` | nvlddmkm 13, 14, 153, at ten a week |
| Changes | WindowsUpdateClient 19, Servicing 9 (Windows features, in the Setup log), Service Control Manager 7045, UserPnp 20001, MsiInstaller 1033 and 1034 |

## Writing a rule

A pack can have a `rules/` folder of YAML files. `jumpbag pack validate` checks them, and the watcher checks them again when it loads them.

```yaml
id: repair.unexpected-shutdown          # starts with the pack name
title: Windows restarted without shutting down cleanly
kind: events                            # events | boot_regression | change
severity: warning                       # info | warning | critical
when:
  log: System                           # never Security
  provider: Microsoft-Windows-Kernel-Power
  ids: [41]
  count: 1                              # events: this many in the window raise a finding
  within_hours: 24
  unless_message: []                    # phrases that mark an event as harmless
explain: >-                             # {count}, {window}, {last} and {provider} are filled in, and {crash} for Kernel-Power 41
  Windows restarted without a clean shutdown {count} time(s) in the last {window} ...
next: get_crash_history tells these apart ...
```

There are three kinds:

- **events**: N matching events in the window raise one finding for that window.
- **boot_regression** (`boot: baseline_boots, factor, min_extra_seconds`): a slow boot is a finding. It has to take at least `factor` times the median of the earlier boots, and at least `min_extra_seconds` longer. `baseline_boots` sets how many boots to compare with. The explanation splits the time before and after sign-in. It also names what Windows says slowed the boot (Diagnostics-Performance 101-110), and lists what changed since the boot before.
- **change**: the watcher only records the event. Later findings use it to say what changed.

A rule never changes anything. You or the agent decide what to do about a finding, and use the normal actions.

## How it runs

- `Watcher` loads the rules and reads the last 30 days of logs, from where it stopped last time. Then it subscribes to each rule's events with `EventLogWatcher`.
- `WatchStore` keeps its data in `%ProgramData%\JumpBag\watcher`. It holds matched events for 35 days, the last 200 findings, and a bookmark for each log. For an event, it keeps the named data fields and the first line of the message.
- The `JumpBag` service (`JumpBag.Service`) runs the watcher as LocalSystem, with a delayed start and below-normal priority.
- Setup puts the service and the packs in `%ProgramFiles%\JumpBag`, where only administrators can write. The service secures the findings folder and `%ProgramData%\JumpBag` above it, so that only SYSTEM and administrators can change them. If another account put its own folder or link there first, the service moves that aside and makes a new one.
- If you run `jumpbag setup` later without `--service`, it leaves the service as it is. It tells you if the service runs another version.
- `jumpbag setup --remove`, from an elevated terminal, removes the service with everything else.

## Tests

Engine tests use made-up events. They cover thresholds, one finding per window, ignored messages, short history, and loading the store again. They also cover the explanation of a slow boot, including details that arrive after the boot.

## Tray icon

The tray icon (`jumpbag-tray.exe`) shows you the watcher's findings without a terminal. It only reads `findings.json`, and needs no administrator rights.

- **The dot** has the color of the worst finding you haven't seen. Green means nothing new, blue is info, amber is a warning and red is critical. The tooltip says what's new.
- **A notification** appears when the service writes a new finding. If several arrive, or some were waiting at start, you get one summary.
- **The list** opens with a left click or "Show all findings". New findings are in bold. Pick one to see the explanation, the evidence and the next step.
- **"Copy for Claude"** puts a prompt with the finding on the clipboard.
- **"Mark as seen" and "Mark all as seen"** apply to you only. The tray keeps them in `%LOCALAPPDATA%\JumpBag\tray-seen.json`.

The tray wakes only when `findings.json` changes, so it uses no CPU while it's idle.

It's off unless you ask. `jumpbag setup --tray` starts it now and at every sign-in (through your Run key). Later setups keep it on and restart it from the new version. To remove it, run `jumpbag setup --remove --tray`. Windows 11 hides new tray icons under the ^ by the clock until you pin them.

The tray also shows when an admin session is open. Without the tray, use `jumpbag session status` or the `session_status` tool. The session also ends by itself when its time is up.
