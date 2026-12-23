<!-- Use for: Find the cause of blue screens (BSOD) - locate crash dumps, analyze them with WinDbg or kd (!analyze -v), translate bugcheck codes and faulting drivers into plain answers, and decide between driver, software and hardware causes. Use when the PC blue-screens, restarts with a stop code, or the user mentions a stop code, minidump or WinDbg. -->

# Blue screens

## Rules

- Analysis is read-only: reading dump files changes nothing. Dumps need administrator rights to read.
- Installing WinDbg is an app install (Confirm tier; see the apps playbook): `winget install --id Microsoft.WinDbg --exact`.
- Symbol downloads go to Microsoft's public symbol server. They contain no personal data.
- Fixes (driver updates, rollbacks, BIOS updates) are changes; propose them. Driver rollbacks go through the drivers pack (drivers playbook).

## 0. Start with `get_crash_history`

It lists blue screens and unexpected shutdowns from the event log, telling a real blue screen from power loss, a shutdown while asleep or hibernating, and a held power button. It also lists the dump files with the bug check read from each header (code, name, usual cause, parameters), and the live kernel reports Windows writes when a driver misbehaves without crashing, named after that driver. Often that's enough to explain the pattern; open a dump in WinDbg only when the probable cause is missing or you need the exact function.

- **Unexpected shutdowns with no bug check** aren't blue screens: power loss, a hard freeze, overheating, or a failing power supply. When they happen while asleep or hibernating, look at Fast Startup and hibernation (power playbook) and the drivers that fail to wake (often Wi-Fi, graphics or USB).
- **Live kernel reports** (for example `UcmUcsiCx.sys`, the USB-C connector manager) mean Windows recovered; repeated ones point at that driver's or the firmware's update.
- **Blue screens with a minidump:** each finding names the drivers on the crashing stack and the **probable cause**: a stop code parameter pointing into a driver, or the first driver on the stack not made by Microsoft (its maker shown). Update, roll back (drivers playbook) or remove what installed that driver; graphics, network, storage and antivirus drivers are the usual ones. When only Windows' own drivers are on the stack, the finding names the area (graphics, storage, network, USB, firmware): the vendor driver for that hardware is the next suspect. This reads the dump directly, without symbols; WinDbg (below) is for the exact function, or when no driver stands out.
- **Live kernel events** (`kind: "live kernel event"`): small dumps Windows keeps with its own reports when it caught a hang and recovered, analysed the same way. A few are normal; repeats with the same code and drivers point at that driver or firmware.

## 1. Find the dumps

- Small dumps: `C:\Windows\Minidump\*.dmp`, one per crash, newest last.
- The full or kernel dump: `C:\Windows\MEMORY.DMP` (only the latest).
- No dumps? The pagefile may be off or too small, or dumps are disabled. Check System Properties, Advanced, Startup and Recovery (Write debugging information: "Automatic memory dump"). Without a dump, use the event logs: System, provider WER-SystemErrorReporting, event 1001, which still records the bugcheck code.

`get_disk_usage` shows whether dump files exist.

## 2. Analyze

**When to go deeper than `get_crash_history`:** it names no third-party driver, crashes continue after rolling back the driver it named, or the stop codes keep changing. Changing codes usually mean hardware: check memory (Windows Memory Diagnostic, or MemTest86 from a USB stick) and the disk (`get_hardware_health`) before analysing dumps.

**WinDbg MCP, when it's connected.** Microsoft's WinDbg (1.2610 or later) can run an MCP server for full dump analysis. Check whether its tools are available in this session before relying on it; don't assume it's there. It runs inside WinDbg with a dump loaded, so the user starts it. Microsoft supports it with VS Code and GitHub Copilot CLI; never suggest turning off its cross-prompt injection protection to make it work elsewhere. When it isn't connected, use `kd` as below.

Command line (fast, scriptable), from an elevated terminal, with WinDbg installed (it includes `kd`; the path varies by install, so find it with `Get-Command kd -ErrorAction SilentlyContinue` or under the WinDbg package folder):

```
kd -z C:\Windows\Minidump\<file>.dmp -y "srv*C:\Symbols*https://msdl.microsoft.com/download/symbols" -c "!analyze -v; q"
```

Or in WinDbg: File, Open dump file, then type `!analyze -v`.

From the output, read:

| Field | Tells you |
| --- | --- |
| `BUGCHECK_CODE` and its name | The kind of crash |
| `MODULE_NAME`, `IMAGE_NAME` | The driver blamed (for example `nvlddmkm.sys`) |
| `PROCESS_NAME` | What was running |
| `STACK_TEXT` | The call chain; the first non-Microsoft module is often the real culprit |
| `FAILURE_BUCKET_ID` | A short summary to search for |

Microsoft modules (`ntoskrnl.exe`, `hal.dll`) are rarely the real cause; they are where the crash surfaced. Look for the third-party driver in the stack, and compare several dumps: the same driver every time is strong evidence; different modules every time points at hardware.

## 3. Translate the code

| Code | Name | Usual cause |
| --- | --- | --- |
| 0x0A, 0xD1 | IRQL_NOT_LESS_OR_EQUAL, DRIVER_IRQL_NOT_LESS_OR_EQUAL | A faulty driver (network, Wi-Fi, USB, antivirus) |
| 0x1A | MEMORY_MANAGEMENT | RAM, or an unstable overclock or XMP |
| 0x3B | SYSTEM_SERVICE_EXCEPTION | A driver, often graphics or antivirus |
| 0x50 | PAGE_FAULT_IN_NONPAGED_AREA | A driver, RAM, or antivirus |
| 0x7E | SYSTEM_THREAD_EXCEPTION_NOT_HANDLED | The named driver |
| 0x7B | INACCESSIBLE_BOOT_DEVICE | Storage controller or driver change, BIOS SATA mode change, failing boot disk |
| 0x9F | DRIVER_POWER_STATE_FAILURE | A driver failing sleep or resume (often Wi-Fi, GPU, USB) |
| 0xEF | CRITICAL_PROCESS_DIED | Corrupted system files (repair playbook) or failing storage |
| 0x116, 0x117 | VIDEO_TDR_FAILURE, VIDEO_TDR_TIMEOUT | GPU driver, overheating or an unstable GPU overclock |
| 0x124 | WHEA_UNCORRECTABLE_ERROR | Hardware: CPU, RAM, overclock, power, motherboard |
| 0x133 | DPC_WATCHDOG_VIOLATION | A driver stuck too long, often storage (old SSD firmware) or network |
| 0x139 | KERNEL_SECURITY_CHECK_FAILURE | A driver corrupting memory, or RAM |

## 4. Recommend, in order

1. Update the blamed driver from the hardware vendor (GPU from NVIDIA, AMD or Intel; chipset, storage and Wi-Fi from the PC maker). If the crashes started after a driver update, roll it back instead. For 0x116, 0x117, 0x119 and 0x141, the [graphics](graphics.md) playbook has the full order.
2. Undo overclocks and XMP/EXPO memory profiles when the code points at hardware.
3. Test RAM: `mdsched.exe` (Windows Memory Diagnostic, at the next reboot); results appear in the System log (MemoryDiagnostics-Results).
4. Check disk health and run the repair playbook's steps for 0xEF and 0x7B.
5. Update the BIOS when the PC maker lists fixes for stability (Confirm tier; suspend BitLocker first, see the bitlocker playbook).
6. Hardware with many different codes: suspect the power supply, overheating or RAM.
