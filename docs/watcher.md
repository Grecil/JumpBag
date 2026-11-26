# The watcher (phase 8)

The watcher turns what Windows records in its event logs into explained findings, without the model and without polling. The spec's test for this phase: idle CPU stays near 0%, and a boot-time regression is detected and explained.

## Rules

Each pack can have a `rules/` folder of YAML files, checked by `jumpbag pack validate` and again when the watcher loads them:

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
explain: >-                             # {count}, {window}, {last} and {provider} are filled in
  Windows restarted without a clean shutdown {count} time(s) in the last {window} ...
next: get_crash_history tells these apart ...
```

- **events**: N matching events within the window raise one finding per window.
- **boot_regression** (`boot: baseline_boots, factor, min_extra_seconds`): a boot at least `factor` times the median of the previous boots, and `min_extra_seconds` slower, is a finding. The explanation splits the time before and after sign-in, names what Windows says slowed it (Diagnostics-Performance 101-110, logged with the boot), and lists the changes recorded since the boot before.
- **change**: matching events are only recorded, as the "what changed" for later findings.

Rules never change anything. Acting on a finding is the model's or the user's call, through the usual typed actions.

## First rules

| Rule | Events |
| --- | --- |
| `startup.boot-regression` | Diagnostics-Performance 100-110 |
| `repair.unexpected-shutdown` | Kernel-Power 41 |
| `repair.blue-screen` (critical) | WER-SystemErrorReporting 1001 |
| `repair.disk-errors` (critical) | disk 7, 51, 153 |
| `repair.ntfs-corruption` | Ntfs 55 |
| `repair.hardware-error-fatal` (critical) | WHEA-Logger 18 |
| `repair.hardware-errors-corrected` | WHEA-Logger 17, 19, 47 (20 a day) |
| `repair.update-failures` | WindowsUpdateClient 20, twice a week (not 0x80073D02: a Store app that was open, which the Store retries) |
| `services.service-crashes` | Service Control Manager 7031, 7034 (3 a day) |
| Changes | WindowsUpdateClient 19, Servicing 9 (Windows features, Setup log), Service Control Manager 7045, UserPnp 20001, MsiInstaller 1033 and 1034 |

## How it runs

- `Watcher` loads the rules, catches up on the last 30 days from where it left off (a bookmark per log), then subscribes to each rule's events with `EventLogWatcher`. Between matching events nothing runs.
- `WatchStore` keeps the matched events (named data fields and the message's first line, 35 days), findings (the last 200) and bookmarks, in `%ProgramData%\JumpBag\watcher`.
- The `JumpBag` service (`JumpBag.Service`, LocalSystem, delayed start, below-normal priority) runs the watcher. `skill/install.ps1 -Service` publishes it and the packs to `%ProgramFiles%\JumpBag`, where only administrators can write, and the service secures the findings folder so only SYSTEM and administrators can change it. `-RemoveService` removes the service, its program folder and its findings.
- Reading findings: `jumpbag findings` and `get_watcher_findings` (the service's), `jumpbag watcher scan` and `get_watcher_findings scan_history=true` (a read-only replay of the logs through the rules, for PCs without the service).

## Tested

- On the test PC, the replay found a boot on 2026-11-22 that took 493 s against a usual 100 s (458 s before sign-in, usually 24) and explained it: the Windows Sandbox feature (Containers-DisposableClientVM) finished turning on during that boot. It also found failing .NET and Windows updates and an unclean shutdown on 2026-11-01.
- The first replay flagged weeks of "updates failing" that were Microsoft Store apps updating while open (0x80073D02); that rule now ignores them.
- The installed service caught up on history to the same three findings, then used **0 ms of CPU in 9 idle minutes**, with private memory flat at 18.5 MB.
- A live event (registering a dummy service, then deleting it) was recorded within seconds, for 47 ms of CPU.
- Engine tests with made-up events cover thresholds, one finding per window, ignored messages, slow-boot explanations (including details that arrive after the boot), short history, and reloading the store.

## Tray icon

`JumpBag.Tray` (`jumpbag-tray.exe`) shows the service's findings to the signed-in user without a terminal. It reads `findings.json`, never writes the service's folder, and needs no administrator rights.

- A dot coloured by the worst finding the user hasn't seen: green (nothing new), blue (info), amber (warning), red (critical). Drawn at runtime, so the repository holds no image files. The tooltip says what's new.
- A Windows notification when the service writes a new finding (one summary when several arrive, or at start for findings not yet seen).
- Left click or "Show all findings": the list (new ones in bold) with the selected finding's explanation, evidence and next step. "Copy for Claude" puts a prompt with the finding on the clipboard; "Mark as seen" and "Mark all as seen" are kept per user in `%LOCALAPPDATA%\JumpBag\tray-seen.json`.
- It wakes only when `findings.json` changes (a file system watcher, no timers): 0 ms of CPU over an idle minute, about 12 MB of private memory, on the test PC.
- `skill/install.ps1 -Tray` publishes it to `%LOCALAPPDATA%\JumpBag\tray` and starts it at sign-in (the user's Run key); `-RemoveTray` removes both. Windows 11 puts new tray icons under the ^ by the clock until they're pinned.

## Next

The weekly check-up (one summary to the model, a short report).
