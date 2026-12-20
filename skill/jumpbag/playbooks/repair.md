<!-- Use for: Repair a damaged Windows installation with DISM and SFC in the right order, read their CBS and DISM logs, check the disk with chkdsk, and clean up the component store safely. Use when Windows behaves strangely, updates keep failing, system apps crash, sfc or DISM report errors, or the user asks about "sfc /scannow", DISM, corrupted system files or chkdsk. -->

# Windows repair: DISM, SFC and chkdsk

## Rules

- **Start with `get_repair_status`.** It reports component store health (DISM's quick check), files SFC couldn't repair, pending restarts, the update services, failed updates with each error code explained, and `recovery`: whether Windows RE is on and how much room the EFI, System Reserved and recovery partitions have. Don't run repairs the status doesn't call for. When it says Windows Update is managed by policy (WSUS, Windows Update for Business, or updates off), tell the user before any update repair: a missing update may be the policy working, and on WSUS DISM RestoreHealth usually can't download repair files (0x800f081f, 0x800f0906, 0x800f0907). The plans of `repair.wu-cache.reset` and `repair.dism-restorehealth` carry the same warning.
- **Repairs go through the repair pack**, so they are journaled and verified:
  - `repair.dism-restorehealth` (Confirm): repairs the component store from Windows Update; verified by DISM's own health check.
  - `repair.sfc` (Confirm): `sfc /scannow`; verified from the CBS log.
  - `repair.wu-cache.reset` (Confirm, with undo): sets the Windows Update download cache aside and starts with an empty one.
  Show `jumpbag plan <action>`, get a yes, then `jumpbag run <action> --yes` through a session (`jumpbag session start`) or from an elevated terminal. DISM and SFC replace damaged files with good copies, so there is nothing to undo, and the plan says so.
- **Read-only checks run freely:** `/ScanHealth`, `/AnalyzeComponentStore`, `sfc /verifyonly`, and reading logs. `chkdsk C: /scan` runs online and can repair NTFS errors online (add `/forceofflinefix` to skip online repair).
- `chkdsk /f` isn't in the pack yet. After the user agrees, run it with administrator rights (`jumpbag exec -- chkdsk D: /f` in a session). On the system drive it can't run while Windows is using it: it asks to schedule the check for the next restart, so have the user run `chkdsk C: /f` in an elevated terminal and answer Y.
- **Never run `DISM /StartComponentCleanup /ResetBase`** unless the user explicitly wants it and understands it: it makes every installed update permanent (they can no longer be uninstalled).
- All of these need administrator rights.

## The order that works

SFC repairs system files *from* the component store; DISM repairs the component store itself. Run DISM first, so SFC has good copies to restore from.

1. **Check the disk is healthy** (`get_hardware_health`). Repairing files on a failing disk is pointless; back up first.
2. **Restart first** if `get_repair_status` says a restart is pending.
3. **Repair the store:** `repair.dism-restorehealth` when the store is "repairable", or before SFC when SFC couldn't repair files. It takes 10 to 30 minutes, needs the internet, and often sits at 62% for a long time; that is normal.
4. **Repair system files:** `repair.sfc`.
5. **Reboot,** then run `repair.sfc` once more. Some fixes only complete after a restart.

**Updates keep failing:** read the error codes in `get_repair_status`. Download and "files missing" errors (0x80070002, 0x8007000D) call for `repair.wu-cache.reset`; component store errors (0x80073712, 0x800F081F) for DISM, then SFC; network errors for the network playbook. The cache reset keeps the old cache as `SoftwareDistribution.agent-backup` until it's deleted; it doesn't touch `catroot2`, which lives in System32 (changing it is a hazard this action doesn't need).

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

- SFC: `$env:windir\Logs\CBS\CBS.log`. Search it for `[SR]` lines: `findstr /c:"[SR]" $env:windir\Logs\CBS\CBS.log`. Lines with "Cannot repair member file" name the files SFC couldn't fix.
- DISM: `$env:windir\Logs\DISM\dism.log`. The last error lines explain failures.

## chkdsk

- `chkdsk C: /scan` checks an NTFS file system online and can repair errors online. Add `/forceofflinefix` to skip online repair and queue defects for `/spotfix` instead.
- If it reports errors: `chkdsk C: /f` schedules a repair at the next reboot for the system drive. That boot takes longer. Use `/r` (find bad sectors) only on HDDs; it is slow, and on a failing drive it can make things worse, so back up first.
- Prefer `Repair-Volume -DriveLetter C -Scan` and then `-SpotFix` (the modern equivalent), which fixes only what the scan found.

## Component store cleanup

- `DISM /Online /Cleanup-Image /AnalyzeComponentStore` (read-only) reports the true size of WinSxS and whether a cleanup is recommended.
- `DISM /Online /Cleanup-Image /StartComponentCleanup` removes superseded components. It is safe, and updates stay uninstallable for a while.
- `/ResetBase`: see the rules above.

## When none of this works

An **in-place upgrade repair** reinstalls Windows while keeping apps and files: Settings, System, Recovery, "Fix problems using Windows Update" (on recent builds), or run setup from a same-version ISO and choose "Keep personal files and apps". Recommend a backup first.

**0x80070643 on a security update, or "We couldn't update the system reserved partition":** `get_repair_status` → `recovery` says which partition is too full. A recovery partition under about 250 MB free can't take WinRE updates (KB5034441); Microsoft's fix (KB5028997) shrinks the Windows partition and grows the recovery one, a manual change to do only with a backup, and the user's call. An EFI or System Reserved partition under about 15 MB free fails feature updates. WinRE off (`winReEnabled: false`): `reagentc /enable` in an elevated terminal, the user's call.

## Without the model: `jumpbag repair fix`

When the person wants to repair Windows on their own, or later, tell them to run `jumpbag repair fix` in a terminal. It checks in the same order as this playbook (a pending restart first, then the component store, system files, and Windows Update), explains the first problem, shows the plan, and asks before each repair; Confirm-tier repairs need "yes" typed out. Run it from an elevated terminal. It stops with advice where no action applies (restart first, an in-place upgrade, Windows Update's services).
