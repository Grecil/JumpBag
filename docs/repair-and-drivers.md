# Repair, crashes and drivers

JumpBag finds out whether Windows needs repair, why it crashes, and which drivers are behind it, and fixes the common cases as transactions.

## Read-only tools

| MCP tool | Command | What it reports |
| --- | --- | --- |
| `get_repair_status` | `jumpbag repair-status` | Component store health (DISM's quick check, through the DISM API because `dism.exe` prints in the display language; needs administrator rights), system files SFC repaired or couldn't repair (from the CBS log, which is always English), pending restarts and why, the Windows Update services, failed updates with each error code explained, the download cache size |
| `get_crash_history` | `jumpbag crashes [--days N]` | Blue screens and unexpected shutdowns from the event log (a real blue screen, power loss, a shutdown while asleep or hibernating, a held power button), crash dumps and live kernel reports with the bug check read from each dump's header, and whether a kernel debugger is installed |
| `get_devices` | `jumpbag devices [--windows-update]` | Problem devices with Device Manager's code explained; for graphics, network, audio, Bluetooth, storage, camera and USB devices and anything with a non-Microsoft driver: the installed driver and its age, older versions still on the PC and the one Windows would fall back to, newer versions on disk but not in use; optionally Windows Update's driver offers |

Device instance IDs are left out of `get_devices`: they can contain serial numbers.

### Crash dumps

For every dump, the tool reads the header (`DUMP_HEADER64`: the `PAGEDU64` signature, the bug check code at 0x38 and its parameters at 0x40, the dump type at 0xF98, the time at 0xFA8), which names the crash. For small dumps (minidumps, and the ones Windows keeps with live kernel reports), it also matches the crashing thread's stack against the loaded drivers. That gives the drivers that were running, who made them, and a probable cause: a stop code parameter that points into a driver, or the first non-Microsoft driver on the stack. It needs no debugger, symbols or internet. Live kernel reports are named after the driver that triggered them, which the tool reports too.

For a full kernel dump (`MEMORY.DMP`), or when the probable cause isn't convincing, use WinDbg's `!analyze -v`; the bsod playbook walks through it.

## The repair pack

| Action | Tier | What it does | Verified by |
| --- | --- | --- | --- |
| `repair.dism-restorehealth` | Confirm, irreversible | `DISM /RestoreHealth` from Windows Update | `component_store_healthy` (DISM API) |
| `repair.sfc` | Confirm, irreversible | `sfc /scannow` | No "Cannot repair member file" in the CBS log in the last three hours |
| `repair.wu-cache.reset` | Confirm, undo | Stops Windows Update, renames `SoftwareDistribution` to `SoftwareDistribution.agent-backup`, starts it with an empty cache | The backup exists and a new cache was created; undo puts the old one back |

DISM and SFC only replace damaged files with good copies, so they are marked irreversible: there is nothing to undo. The cache reset leaves `catroot2` alone: it lives in System32, and changing it is a hazard the reset doesn't need.

## The drivers pack

| Action | Tier | Devices | Dead-man's switch |
| --- | --- | --- | --- |
| `drivers.backup` | Auto + undo | Every non-Microsoft driver, to `%ProgramData%\JumpBag\driver-backups\all-<date>` | none |
| `drivers.rollback` | Confirm, undo | Audio, camera, Bluetooth, scanner, fingerprint, printer | none |
| `drivers.rollback-network` | Confirm, undo | Wi-Fi and Ethernet | `gateway_reachable`, 90 s |
| `drivers.rollback-display` | Confirm, undo | Graphics | `display_active`, 60 s |

A rollback works like Device Manager's "Roll Back Driver": the installed package is exported to `%ProgramData%\JumpBag\driver-backups\<device>\<version>`, removed with `pnputil /delete-driver /uninstall`, and Windows installs the best remaining version. When that version is newer than the installed one (a newer driver is already on the PC but not in use yet), the rollback is refused, since it would move forward. Undo reinstalls the export. The device is named as `get_devices` shows it, and found through pnputil's `/enum-devices /drivers` XML. Windows 11 24H2 and later write it; on older versions (Windows 10, Windows 11 before 24H2) the engine rebuilds the same XML from WMI and the INF files each driver package keeps in `%SystemRoot%\INF` (`Get-DriverInventory`), with approximate ranks (hardware ID matches before compatible ID matches). A test on a 24H2+ PC checks the rebuild agrees with pnputil's own list.

Refused: Windows' own drivers, devices with no other driver on the PC, graphics whose only fallback is the basic display driver, and storage controllers, USB controllers and input devices, where a bad driver can stop Windows from booting or leave no keyboard.

`display_active` passes when a display is attached to the desktop and no graphics adapter reports a problem; like the other dead-man checks, it takes no arguments.

## Testing

- Unit tests cover the pnputil XML (older versions, fallbacks, extensions, newer-not-in-use), problem codes, the dump header, Kernel-Power and WER events, live report names, the CBS log, Windows Update error codes, and every finding.
- Pack tests plan every action and run the read-only steps inside the engine's script session; the drivers test asks every real device on the machine whether it can be rolled back and accepts only a yes or the expected reason.
- `tests/vm/run-in-sandbox.ps1 -Test repair` runs the repair pack in Windows Sandbox: the cache reset and its undo, SFC, and DISM RestoreHealth.
- Driver rollbacks need real hardware with older drivers on it, so they aren't part of the automated tests.

Undo of a rollback compares driver versions, not package names: Windows reinstalls an exported driver under a new `oemNN.inf` name.
