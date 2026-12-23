<!-- Use for: Find out what actually happened on a Windows PC from its event logs - which log and event ID answers which question (unexpected shutdowns, crashes, blue screens, disk and hardware errors, failed services, driver problems, who restarted the PC), with ready Get-WinEvent queries. Use when diagnosing crashes, restarts, freezes, failing hardware or services, or when the user asks about Event Viewer or event IDs. -->

# Event logs

## Rules

- Reading logs is read-only and always allowed. The Security log needs administrator rights; System and Application usually don't.
- **Never clear logs** (`wevtutil cl`, `Clear-EventLog`). They are evidence; clearing them is also a typical malware step.
- Logs contain user names, paths and network names, all returned as they are. Summarize; don't paste whole events.
- `get_hardware_health` and `get_boot_performance` already summarize the common cases, as do `get_crash_history` (blue screens, unexpected shutdowns) and `get_repair_status` (failed updates). Go to the logs for details or the cases they don't cover.
- **Use `query_event_log` for everything else** (also `jumpbag events`). It's read-only, groups repeats (source and event ID, with count and first and last time), and reads any log, the Security log included when this client runs elevated. Examples:
  - What's been failing this week: `query_event_log days=7` (System, errors and critical).
  - One source: `query_event_log provider="Service Control Manager" ids=[7000,7023,7031]`.
  - Other logs: `log="Application"`, `log="Microsoft-Windows-WLAN-AutoConfig/Operational" level=["all"]`.
  - A word in the message: `contains="disk"`. `group=false` lists events newest first.
- Many errors are noise on a healthy PC: DCOM 10010/10016, a service that "failed to start" because its program was uninstalled, and firewall config reads denied at boot. Judge by count, recency and whether they line up with the user's problem in time.

## Query pattern (PowerShell, when the user runs it themselves)

```powershell
Get-WinEvent -FilterHashtable @{ LogName = 'System'; Id = 41, 6008; StartTime = (Get-Date).AddDays(-30) } |
    Select-Object TimeCreated, Id, ProviderName, Message -First 20
```

Filter by `ProviderName` when IDs are reused by different sources. Use `-MaxEvents` on busy logs. For raw XML (to read named data fields): `$event.ToXml()`.

## Which event answers which question

| Question | Log | Provider | IDs |
| --- | --- | --- | --- |
| Did it shut down unexpectedly? | System | Microsoft-Windows-Kernel-Power | 41 (rebooted without a clean shutdown) |
| | System | EventLog | 6008 (previous shutdown unexpected) |
| Who or what restarted it? | System | User32 | 1074 (names the process and user, for example Windows Update) |
| When did it boot or shut down? | System | Microsoft-Windows-Kernel-General | 12 (start), 13 (shutdown) |
| Blue screens | System | Microsoft-Windows-WER-SystemErrorReporting | 1001 (bugcheck code; see the bsod playbook) |
| App crashes | Application | Application Error | 1000 (app, module and exception code) |
| App freezes | Application | Application Hang | 1002 |
| Disk problems | System | disk / stornvme / storahci | 7 (bad block), 51 (paging error), 153 (I/O retried), 129 (reset) |
| File system corruption | System | Ntfs | 55, 98 |
| Hardware errors (CPU, RAM, PCIe) | System | Microsoft-Windows-WHEA-Logger | 17, 18, 19, 47 (17 and 47 are corrected; 18 is fatal) |
| GPU driver crashed and recovered | System | Display | 4101 |
| NVIDIA driver errors, often with no 4101 beside them | System | nvlddmkm | 13, 14, 153 |
| A service failed | System | Service Control Manager | 7000, 7001, 7009, 7023, 7031, 7034 |
| A driver failed to load | System | Microsoft-Windows-Kernel-PnP | 219 |
| Windows Update results | System | Microsoft-Windows-WindowsUpdateClient | 19 (installed), 20 (failed) |
| Slow boots | Microsoft-Windows-Diagnostics-Performance/Operational | – | 100 (boot time), 101-110 (what slowed it; admin) |
| DNS failures | System | Microsoft-Windows-DNS-Client | 1014 |
| Sign-ins | Security (admin) | Microsoft-Windows-Security-Auditing | 4624 (success), 4625 (failure) |

## Reading the patterns

- **Kernel-Power 41 with no blue screen (1001)** usually means power loss, a held power button, a drained battery, or overheating. If they repeat under load, suspect the power supply or cooling.
- **WHEA 18, or many 17/19** points at hardware: CPU, RAM, an overclock, or a motherboard problem. Suggest undoing overclocks and running a memory test (`mdsched`).
- **Disk 7, 51 or 153, or Ntfs 55** means back up now, then check disk health.
- **Display 4101 or nvlddmkm 13, 14, 153** repeating means GPU driver problems or an unstable GPU. `get_crash_history` groups them by hang; follow the graphics playbook. Provider `disk` also has a 153, which is something else.
- **Many Service Control Manager 7031 or 7034 for one service** means it keeps crashing; check its app's updates.

## Exporting for someone else

`wevtutil epl System "$env:USERPROFILE\Desktop\system.evtx" /q:"*[System[TimeCreated[timediff(@SystemTime) <= 604800000]]]"` exports the last 7 days (read-only for the source). Tell the user it contains personal details before they share it.
