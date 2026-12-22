# Crashes and hardware health

Goal: say whether the machine is stable and healthy, and what is behind any problems.

1. Call `get_hardware_health` (default 30 days; use `days` up to 90 for longer history). Call `get_crash_history` with the same `days` for blue screens and unexpected shutdowns.
2. Stability: Windows' `stabilityIndex` runs from 1 to 10. Above 9 is very stable; under 7 deserves a look; under 5 means frequent problems.
3. Explain the counts:
   - **App crashes and hangs**: `mostCrashingApps` shows the repeat offenders, and `crashCauses` says why: each groups crashes by app, faulting module and exception code, with `meaning` naming the likely culprit (a graphics driver, an overlay, the .NET or Visual C++ runtime, the app itself, or another program's DLL). Act on what it names; don't guess from the app name alone.
   - **Blue screens**: any at all matters. `get_crash_history` reads each dump's stop code and its usual cause, and the live kernel reports that name a misbehaving driver; follow the [bsod](../bsod.md) playbook from there.
   - **Unexpected shutdowns** (`get_crash_history`): usually power loss, a drained battery, a forced power-off, or overheating. More than 2 in 30 days is worth investigating.
   - **Failed updates** (`failedUpdates`) are Windows and driver updates. A few are normal (Windows retries them). Many failures in a row suggests running the Windows Update troubleshooter (Settings, System, Troubleshoot).
   - **Failed app updates** (`failedAppUpdates`) are Microsoft Store apps. Error `0x80073D02` means the app was open during the update. That's harmless; it installs later. Don't present these as a Windows Update problem.
4. Disks: any `health` other than "healthy" is urgent: tell the user to back up now. With administrator rights you also get temperature (over 70 °C on an NVMe drive is hot), wear (percent of rated life used) and error counts.
5. Battery: `wearPercent` is how much capacity is lost against the original design. Under 20% is normal ageing; over 40% means noticeably shorter battery life; consider replacing. Mention `cycleCount` if present.
6. Summarize as: stable or not, the main problem with its likely cause, and the next step.
