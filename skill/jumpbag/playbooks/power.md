<!-- Use for: Diagnose battery, sleep and power problems with powercfg - battery health and drain reports, sleep study, what keeps the PC awake or wakes it up, hibernation and Fast Startup, and power plans. Use when the battery drains fast or overnight, the laptop won't sleep or wakes by itself, it gets hot in a bag, or the user asks about powercfg, power plans or hibernation. -->

# Power and battery: powercfg

## Rules

- **Look first:** `get_power_status` (read-only) answers most questions without reports: which sleep states work (including Modern Standby), the plan's processor caps and wake timer settings plugged in and on battery, how fast the processor runs and whether Windows is limiting it, temperatures where the PC reports them, the last two weeks of wakes and what caused each, the devices and scheduled tasks allowed to wake the PC, and what keeps it awake right now. Its findings explain the usual causes. Use the reports below for detail (battery wear, Modern Standby drain per app).
- **Read-only reports run freely.** Most need administrator rights.
- **Changes:** `power.plan.set`, `power.hibernation.disable` and `.enable` are actions with undo. For anything else (a plan's other settings, wake timers), take a checkpoint first: it saves every plan's settings plugged in and on battery, and `jumpbag rollback` puts them back. Device wake settings aren't in it: note what `powercfg /devicequery wake_armed` lists before changing them, so they can be put back. Show the exact command and get a yes first.
- Reports are written as HTML files. Save them to a folder the user can open, read the key numbers out, and don't paste personal details from them.

## Which command answers what

| Question | Command | Admin |
| --- | --- | --- |
| How worn is the battery? | `powercfg /batteryreport /output "$env:USERPROFILE\Desktop\battery-report.html"` | No |
| Why did it drain overnight or in standby? | `powercfg /sleepstudy /output "$env:USERPROFILE\Desktop\sleep-study.html"` (Modern Standby devices) | Yes |
| What keeps it awake right now? | `powercfg /requests` | Yes |
| What woke it up last time? | `powercfg /lastwake` | No |
| What may wake it in future? | `powercfg /waketimers` and `powercfg /devicequery wake_armed` | Yes / No |
| Which sleep states work? | `powercfg /a` | No |
| General power problems | `powercfg /energy /output "$env:USERPROFILE\Desktop\energy-report.html"` (watches for 60 s) | Yes |
| Which plan is active? | `powercfg /getactivescheme` and `powercfg /list` | No |

`get_hardware_health` already gives battery wear and cycle count; the battery report adds history and estimated runtime.

## Reading the reports

- **Battery report:** compare *Design capacity* with *Full charge capacity* (wear), read *Cycle count*, and look at *Battery capacity history* (a steady decline is normal ageing; a sudden drop suggests a fault) and *Battery life estimates*.
- **Sleep study:** each standby session shows drain per hour and the top offenders (named components or processes). Drain above about 1-2% per hour in standby points at a process or device keeping it active.
- **`/requests`:** lists processes and drivers holding the system awake (DISPLAY, SYSTEM, EXECUTION). Media players, browser tabs playing audio, and remote-desktop or VPN software are common.
- **`/lastwake` and `/waketimers`:** usually Windows Update maintenance, a network adapter, or a mouse.

## Common fixes (propose, then run after a yes)

| Problem | Fix |
| --- | --- |
| A mouse or network card wakes the PC | `powercfg /devicedisablewake "<device name from /devicequery>"` (undo with `/deviceenablewake`) |
| Wake timers wake it at night | Settings for scheduled maintenance, or turn off "Allow wake timers" in the plan's advanced settings |
| An app blocks sleep | Close or update it; `powercfg /requestsoverride` exists but hides the cause, so prefer fixing the app |
| Laptop hot in a bag | Check `/sleepstudy` and `/lastwake`; set lid close to Hibernate on battery (Control Panel, Power Options) |
| Need hibernation (and Fast Startup) | `power.hibernation.enable`. `power.hibernation.disable` removes `hiberfil.sys` and turns Fast Startup off too |

## Power plans

- `power.plan.set` switches to Balanced, High performance or Power saver, and undo goes back to the old plan. For any other plan, `powercfg /list` shows its GUID and `powercfg /setactive <GUID>` switches. Note the old GUID first.
- Many modern laptops expose only "Balanced", with Best performance and Best power efficiency modes in Settings (Power mode). Don't recreate hidden plans unless the user asks.
- On desktops, "High performance" is mostly about keeping the CPU at high clocks; it doesn't speed up most work and uses more power.
