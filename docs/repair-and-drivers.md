# Repair, crashes and drivers (phase 5)

Phase 5 finds out whether Windows needs repair, why it crashes, and which drivers are behind it, and fixes the common cases as transactions.

## Read-only tools

| MCP tool | Command | What it reports |
| --- | --- | --- |
| `get_repair_status` | `jumpbag repair-status` | Component store health (DISM's quick check, through the DISM API because `dism.exe` prints in the display language; needs administrator rights), system files SFC repaired or couldn't repair (from the CBS log, which is always English), pending restarts and why, the Windows Update services, failed updates with each error code explained, the download cache size |
| `get_crash_history` | `jumpbag crashes [--days N]` | Blue screens and unexpected shutdowns from the event log (a real blue screen, power loss, a shutdown while asleep or hibernating, a held power button), crash dumps and live kernel reports with the bug check read from each dump's header, and whether a kernel debugger is installed |
| `get_devices` | `jumpbag devices [--windows-update]` | Problem devices with Device Manager's code explained; for graphics, network, audio, Bluetooth, storage, camera and USB devices and anything with a non-Microsoft driver: the installed driver and its age, older versions still on the PC and the one Windows would fall back to, newer versions on disk but not in use; optionally Windows Update's driver offers |

Device instance IDs are left out of `get_devices`: they can contain serial numbers.

### Crash dumps

The tool reads only each dump's header (`DUMP_HEADER64`: the `PAGEDU64` signature, the bug check code at 0x38 and its parameters at 0x40, the dump type at 0xF98, the time at 0xFA8). That names the crash, not the driver behind it. For the driver, WinDbg's `!analyze -v` is still the tool; the bsod playbook walks through it. Live kernel reports are named after the driver that triggered them, which the tool reports.

## The repair pack

| Action | Tier | What it does | Verified by |
| --- | --- | --- | --- |
| `repair.dism-restorehealth` | Confirm, irreversible | `DISM /RestoreHealth` from Windows Update | `component_store_healthy` (DISM API) |
| `repair.sfc` | Confirm, irreversible | `sfc /scannow` | No "Cannot repair member file" in the CBS log in the last three hours |
| `repair.wu-cache.reset` | Confirm, undo | Stops Windows Update, renames `SoftwareDistribution` to `SoftwareDistribution.agent-backup`, starts it with an empty cache | The backup exists and a new cache was created; undo puts the old one back |

DISM and SFC only replace damaged files with good copies, so they are marked irreversible: there is nothing to undo. The cache reset leaves `catroot2` alone, because it lives in System32 and deleting from System32 is on the Never list.

## The drivers pack

| Action | Tier | Devices | Dead-man's switch |
| --- | --- | --- | --- |
| `drivers.backup` | Auto + undo | Every non-Microsoft driver, to `%ProgramData%\JumpBag\driver-backups\all-<date>` | none |
| `drivers.rollback` | Confirm, undo | Audio, camera, Bluetooth, scanner, fingerprint, printer | none |
| `drivers.rollback-network` | Confirm, undo | Wi-Fi and Ethernet | `gateway_reachable`, 90 s |
| `drivers.rollback-display` | Confirm, undo | Graphics | `display_active`, 60 s |

A rollback works like Device Manager's "Roll Back Driver": the installed package is exported to `%ProgramData%\JumpBag\driver-backups\<device>\<version>`, removed with `pnputil /delete-driver /uninstall`, and Windows installs the best remaining version. Undo reinstalls the export. The device is named as `get_devices` shows it, and found through pnputil's `/enum-devices /drivers` XML. Windows 11 24H2 and later write it; on older versions (Windows 10, Windows 11 before 24H2) the engine rebuilds the same XML from WMI and the INF files each driver package keeps in `%SystemRoot%\INF` (`Get-DriverInventory`), with approximate ranks (hardware ID matches before compatible ID matches). A test on a 24H2+ PC checks the rebuild agrees with pnputil's own list.

Refused: Windows' own drivers, devices with no other driver on the PC, graphics whose only fallback is the basic display driver, and storage controllers, USB controllers and input devices, where a bad driver can stop Windows from booting or leave no keyboard.

`display_active` passes when a display is attached to the desktop and no graphics adapter reports a problem; like the other dead-man checks, it takes no arguments.

## Testing

- Unit tests cover the pnputil XML (older versions, fallbacks, extensions, newer-not-in-use), problem codes, the dump header, Kernel-Power and WER events, live report names, the CBS log, Windows Update error codes, and every finding.
- Pack tests plan every action and run the read-only steps inside the engine's ConstrainedLanguage session; the drivers test asks every real device on the machine whether it can be rolled back and accepts only a yes or the expected reason.
- `tests/vm/run-in-sandbox.ps1 -Test repair` runs the repair pack in Windows Sandbox: the cache reset and its undo, SFC, and DISM RestoreHealth.
- Driver rollbacks need real hardware with older drivers on it; they are tested on a willing owner's PC, with each rollback undone afterwards.

### Live tests (2026-11-23, a Lenovo laptop on Windows 11 Insider build 26300)

| Test | Result |
| --- | --- |
| `drivers.rollback` on NVIDIA High Definition Audio | 1.4.5.7 exported and removed; Windows installed 1.4.2.6 (23 s). Undo reinstalled 1.4.5.7 (4 s) under a new package name (oem109 instead of oem210), which is why undo compares versions, not package names |
| `drivers.rollback-network` on Intel Wi-Fi 6 AX201 | 22.160.0.4 → 22.80.0.9; Wi-Fi reconnected and the dead-man's switch kept the change after 90 s. Undo restored 22.160.0.4 in 8 s, and the internet came back |
| `drivers.rollback-display` on NVIDIA GeForce RTX 3050 | Refused, as designed: the only fallback is Windows' basic display driver. Testing a graphics rollback needs a PC with an older vendor driver in the store |
| `repair.dism-restorehealth` on the same PC, whose component store `get_repair_status` (and `DISM /CheckHealth`) reported as repairable | Repaired from Windows Update in 17.5 minutes; `component_store_healthy` confirmed "healthy" through the DISM API; no restart needed |
| `repair.sfc` afterwards | Finished in 2.5 minutes; the CBS log shows "Repairing 0 components", so system files were intact once the store was repaired |
| The repair test in Windows Sandbox | Not run: this Insider build's Sandbox enforces an App Control policy that blocks unsigned builds |
