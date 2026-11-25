# The watcher (phase 8)

The watcher turns what Windows records in its event logs into explained findings, without the model and without polling. The spec's test for this phase: idle CPU stays near 0%, and a boot-time regression is detected and explained.

## Rules

Each pack can have a `rules/` folder of YAML files, checked by `agent pack validate` and again when the watcher loads them:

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
- `WatchStore` keeps the matched events (named data fields and the message's first line, 35 days), findings (the last 200) and bookmarks, in `%ProgramData%\Agent\watcher`.
- The `AgentWatcher` service (`Agent.Service`, LocalSystem, delayed start, below-normal priority) runs the watcher. `skill/install.ps1 -Service` publishes it and the packs to `%ProgramFiles%\Agent`, where only administrators can write, and the service secures the findings folder so only SYSTEM and administrators can change it. `-RemoveService` removes the service, its program folder and its findings.
- Reading findings: `agent findings` and `get_watcher_findings` (the service's), `agent watcher scan` and `get_watcher_findings scan_history=true` (a read-only replay of the logs through the rules, for PCs without the service).

## Tested

- On the test PC, the replay found a boot on 2026-11-22 that took 493 s against a usual 100 s (458 s before sign-in, usually 24) and explained it: the Windows Sandbox feature (Containers-DisposableClientVM) finished turning on during that boot. It also found failing .NET and Windows updates and an unclean shutdown on 2026-11-01.
- The first replay flagged weeks of "updates failing" that were Microsoft Store apps updating while open (0x80073D02); that rule now ignores them.
- The installed service caught up on history to the same three findings, then used **0 ms of CPU in 9 idle minutes**, with private memory flat at 18.5 MB.
- A live event (registering a dummy service, then deleting it) was recorded within seconds, for 47 ms of CPU.
- Engine tests with made-up events cover thresholds, one finding per window, ignored messages, slow-boot explanations (including details that arrive after the boot), short history, and reloading the store.

## Next

The tray app (findings without opening a terminal) and the weekly check-up (one summary to the model, a short report).
