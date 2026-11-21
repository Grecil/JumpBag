---
name: windows-repair
description: Repair a damaged Windows installation with DISM and SFC in the right order, read their CBS and DISM logs, check the disk with chkdsk, and clean up the component store safely. Use when Windows behaves strangely, updates keep failing, system apps crash, sfc or DISM report errors, or the user asks about "sfc /scannow", DISM, corrupted system files or chkdsk.
---

# Windows repair: DISM, SFC and chkdsk

## Rules

- **Read-only checks run freely:** `DISM ... /CheckHealth`, `/ScanHealth`, `/AnalyzeComponentStore`, `sfc /verifyonly`, `chkdsk C: /scan`, and reading logs.
- **Repairs change system files.** `DISM /RestoreHealth`, `sfc /scannow` and `chkdsk /f` are Confirm tier. Explain them, get a yes, then run them from an elevated terminal. They are not in the journal yet (the repair pack is phase 5), so say that undo isn't possible. They are Microsoft's own supported repairs.
- **Never run `DISM /StartComponentCleanup /ResetBase`** unless the user explicitly wants it and understands it: it makes every installed update permanent (they can no longer be uninstalled).
- All of these need administrator rights.

## The order that works

SFC repairs system files *from* the component store; DISM repairs the component store itself. Run DISM first, so SFC has good copies to restore from.

1. **Check the disk is healthy** (`get_hardware_health`). Repairing files on a failing disk is pointless; back up first.
2. **Quick check:** `DISM /Online /Cleanup-Image /CheckHealth`. This takes seconds and only reads flags already recorded.
3. **Full scan:** `DISM /Online /Cleanup-Image /ScanHealth`. Read-only, 5 to 20 minutes.
4. **Repair the store:** `DISM /Online /Cleanup-Image /RestoreHealth`. It downloads clean files from Windows Update, takes 10 to 30 minutes, and often sits at 62% for a long time; that is normal.
5. **Repair system files:** `sfc /scannow`.
6. **Reboot,** then run `sfc /scannow` once more. Some fixes only complete after a restart.

## Reading the results

| SFC says | Meaning | Next |
| --- | --- | --- |
| "did not find any integrity violations" | System files are fine | Look elsewhere (drivers, apps, event logs) |
| "found corrupt files and successfully repaired them" | Fixed | Reboot; check the problem is gone |
| "found corrupt files but was unable to fix some of them" | The store copy is bad too | Run DISM `/RestoreHealth`, then SFC again |
| "could not perform the requested operation" | Usually a pending reboot or a damaged servicing stack | Reboot, then retry; else repair from install media (below) |

DISM errors:

| Error | Meaning | Next |
| --- | --- | --- |
| `0x800f081f`, "source files could not be found" | Windows Update can't supply clean files | Use an install image as the source (below) |
| `0x800f0906` | Download failed | Check the network and proxy, then retry |
| `0x800f0954` | Policy (often WSUS on managed PCs) blocks Windows Update | Use an install image source |

**Repairing from an install image.** Mount a Windows ISO of the same version and edition (double-click it; say it mounts as E:), then:

```
DISM /Online /Cleanup-Image /RestoreHealth /Source:wim:E:\sources\install.wim:1 /LimitAccess
```

The `:1` is the image index; list them with `DISM /Get-WimInfo /WimFile:E:\sources\install.wim` and pick the edition that matches. If the ISO has `install.esd`, use `esd:` instead of `wim:`.

## Logs

- SFC: `%windir%\Logs\CBS\CBS.log`. Search it for `[SR]` lines: `findstr /c:"[SR]" %windir%\Logs\CBS\CBS.log`. Lines with "Cannot repair member file" name the files SFC couldn't fix.
- DISM: `%windir%\Logs\DISM\dism.log`. The last error lines explain failures.

## chkdsk

- `chkdsk C: /scan` checks the file system online and read-only. It is safe any time.
- If it reports errors: `chkdsk C: /f` schedules a repair at the next reboot for the system drive. That boot takes longer. Use `/r` (find bad sectors) only on HDDs; it is slow, and on a failing drive it can make things worse, so back up first.
- Prefer `Repair-Volume -DriveLetter C -Scan` and then `-SpotFix` (the modern equivalent), which fixes only what the scan found.

## Component store cleanup

- `DISM /Online /Cleanup-Image /AnalyzeComponentStore` (read-only) reports the true size of WinSxS and whether a cleanup is recommended.
- `DISM /Online /Cleanup-Image /StartComponentCleanup` removes superseded components. It is safe, and updates stay uninstallable for a while.
- `/ResetBase`: see the rules above.

## When none of this works

An **in-place upgrade repair** reinstalls Windows while keeping apps and files: Settings, System, Recovery, "Fix problems using Windows Update" (on recent builds), or run setup from a same-version ISO and choose "Keep personal files and apps". Recommend a backup first.
