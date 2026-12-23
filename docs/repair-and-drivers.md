# Repair, crashes and drivers

JumpBag finds out whether Windows needs a repair, why it crashes, and which drivers are behind it. It can also fix the common cases.

## Read-only tools

| MCP tool | Command | What it reports |
| --- | --- | --- |
| `get_repair_status` | `jumpbag repair-status` | The health of the component store (needs administrator rights). System files that SFC repaired or couldn't repair. Waiting restarts and why. The Windows Update services, failed updates that haven't installed since, with each error code explained, and the size of the download cache |
| `get_crash_history` | `jumpbag crashes [--days N]` | Blue screens and unexpected shutdowns. Times when the graphics driver stopped responding, and NVIDIA's own driver errors. Crash dumps and live kernel reports, with the stop code from each dump. Whether a kernel debugger is installed |
| `get_devices` | `jumpbag devices [--windows-update]` | Devices with a problem, with Device Manager's code explained. The installed driver and its age. Older versions still on the PC, and the one Windows would go back to. Newer versions that aren't in use. Optionally, the drivers that Windows Update offers |

Some details:

- The component store check uses the DISM API, because `dism.exe` prints in the display language. The SFC results come from the CBS log, which is always in English.
- The crash history tells a real blue screen from a power loss, a shutdown during sleep or hibernation, and a held power button.
- `get_devices` lists drivers for graphics, network, audio, Bluetooth, storage, camera and USB devices. It also lists any device with a driver that isn't from Microsoft. It leaves out device instance IDs, because they can contain serial numbers.

### Crash dumps

The header of a dump names the crash, and the tool reads it from every dump. In a small dump, it also compares the stack of the crashed thread with the loaded drivers. Minidumps are small dumps, and so are the ones Windows keeps with live kernel reports.

That gives you the drivers that were running, who made them, and a probable cause. The cause is a driver that a stop code parameter points into, or the first driver on the stack that isn't from Microsoft. This needs no debugger, symbols or internet. Windows names a live kernel report after the driver that triggered it, and the tool reports that too.

For a full kernel dump (`MEMORY.DMP`), or when the probable cause doesn't convince you, use `!analyze -v` in WinDbg. The bsod playbook shows how.

The tool reads these fields of `DUMP_HEADER64`:

- the `PAGEDU64` signature
- the stop code at 0x38, and its parameters at 0x40
- the dump type at 0xF98
- the time at 0xFA8

## The repair pack

| Action | Tier | What it does | How it checks the result |
| --- | --- | --- | --- |
| `repair.dism-restorehealth` | Confirm, no undo | `DISM /RestoreHealth` from Windows Update | `component_store_healthy` (the DISM API) |
| `repair.sfc` | Confirm, no undo | `sfc /scannow` | The CBS log has no "Cannot repair member file" in the last three hours |
| `repair.wu-cache.reset` | Confirm + undo | Stops Windows Update, renames `SoftwareDistribution` to `SoftwareDistribution.agent-backup`, and starts it with an empty cache | The backup exists, and Windows made a new cache. Undo puts the old one back |

DISM and SFC only replace damaged files with good copies, so there's nothing to undo. The cache reset leaves `catroot2` alone. That folder is in System32, and the reset doesn't need to touch it.

## The drivers pack

| Action | Tier | Devices | Dead-man's switch |
| --- | --- | --- | --- |
| `drivers.backup` | Auto + undo | Every driver that isn't from Microsoft. The copy goes to `%ProgramData%\JumpBag\driver-backups\all-<date>` | none |
| `drivers.rollback` | Confirm + undo | Audio, camera, Bluetooth, scanner, fingerprint, printer | none |
| `drivers.rollback-network` | Confirm + undo | Wi-Fi and Ethernet | `gateway_reachable`, 90 s |
| `drivers.rollback-display` | Confirm + undo | Graphics | `display_active`, 60 s |

A rollback works like "Roll Back Driver" in Device Manager:

1. It exports the installed package to `%ProgramData%\JumpBag\driver-backups\<device>\<version>`.
2. It removes the package with `pnputil /delete-driver /uninstall`.
3. Windows installs the best version that's left.

Undo installs the exported package again. Windows gives it a new `oemNN.inf` name, so undo compares driver versions and not package names.

When `drivers.backup` or a rollback runs elevated, it closes `%ProgramData%\JumpBag\driver-backups` to other accounts. A rollback and its undo refuse a backup that another account could change. The error names the backup and the reason. A rollback checks the backup before it removes the driver.

You name the device as `get_devices` shows it.

**It refuses:**

- Windows' own drivers
- a device with no other driver on the PC
- a rollback that would install a newer driver. That happens when a newer one is on the PC but not in use yet
- graphics, when the only driver left is Windows' basic one
- storage controllers, USB controllers and input devices. With a bad driver there, Windows may not start, or you'd have no keyboard

`display_active` passes when a display is attached to the desktop and no graphics adapter reports a problem.

**Older versions of Windows.** JumpBag finds drivers with pnputil's `/enum-devices /drivers` XML, which needs Windows 11 24H2 or later. On older versions, the engine's `Get-DriverInventory` builds the same XML from WMI and the INF files in `%SystemRoot%\INF`. The driver ranks are approximate there: a hardware ID match comes before a compatible ID match. A test on a 24H2 PC checks that this agrees with pnputil.

## Testing

- Unit tests cover every finding, the pnputil XML, problem codes and the dump header. They also cover shutdown and crash events, live report names, the CBS log and Windows Update error codes.
- Pack tests plan every action and run the read-only steps in the engine's own PowerShell session. The drivers test asks every device on the PC whether it can be rolled back. It accepts only a yes or the expected reason.
- `tests/vm/run-in-sandbox.ps1 -Test repair` runs the repair pack in Windows Sandbox: the cache reset and its undo, SFC, and DISM RestoreHealth.
- A driver rollback needs a device with an older driver, so it isn't in the automated tests. All three rollbacks and their undo passed by hand in a Hyper-V VM on 18 December 2026.
