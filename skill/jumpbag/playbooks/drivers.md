<!-- Use for: Find problem devices and outdated, broken or mismatched drivers on Windows, roll a device back to its previous driver with undo, back up drivers, and point to official updates. Use when a device shows a yellow mark or error code in Device Manager, something broke after a driver or Windows update (Wi-Fi drops, no sound, graphics glitches, Bluetooth gone), the user asks to update or roll back a driver, or before a clean install. -->

# Drivers

## Rules

- **Start with `get_devices`.** It lists problem devices with Device Manager's code explained, and for graphics, network, audio, Bluetooth, storage, camera and USB devices plus anything with a non-Microsoft driver: the installed driver and its age, older versions still on the PC (and which one a rollback would return to), and newer versions on disk but not in use. `windows_update: true` also searches Windows Update for driver updates (online, up to a minute).
- **Official sources only:** Windows Update (Settings, Windows Update, Advanced options, Optional updates) or the PC or device maker's site. Never driver-updater tools or driver-download sites.
- **Rollbacks go through the drivers pack**, which exports the current driver first so undo can reinstall it:
  - `drivers.rollback`: audio, camera, Bluetooth, scanner, fingerprint and printer devices.
  - `drivers.rollback-network`: Wi-Fi and Ethernet. The connection drops for a while, including this session's; if the router doesn't answer within 90 seconds afterwards, it reverts on its own.
  - `drivers.rollback-display`: graphics. The screen goes black briefly; if no display works within 60 seconds afterwards, it reverts on its own. Refused when the only fallback is Windows' basic display driver.
  All are Confirm tier: show `jumpbag plan <action> device="<name>"`, get a yes, run with `--yes`. Use the device name exactly as `get_devices` shows it.
- **Not in the pack:** storage controllers, USB controllers and input devices. A bad driver there can stop Windows from booting or leave no keyboard, and the pack's undo can't run then. If the user wants it anyway, `pnputil` from an elevated shell does it: take `drivers.backup` first, and check Safe Mode and the BitLocker recovery key are reachable.
- **A driver or anti-cheat that won't load with Memory Integrity on.** Windows Security, Device security, Core isolation lists the incompatible drivers. First look for an updated driver or version from its maker. Only when the user needs that driver or software and no update exists, offer `compatibility.memory-integrity.disable` (Confirm tier, restart): say plainly that it lowers protection against malicious drivers, and that `compatibility.memory-integrity.enable` turns it back on once the driver is updated. For frame rates it is the user's call: it costs a few percent in some games; say what it protects against.
- **Before risky driver work or a clean install:** `drivers.backup` exports every non-Microsoft driver to `%ProgramData%\JumpBag\driver-backups\all-<date>`.

## Playbooks

**"It broke after an update."** `get_devices`: find the device, check whether `older` has a version from the same maker and what `fallbackIfRemoved` is. If the problem began when the current driver arrived, propose the matching rollback action. After it, check the problem is gone; if not, `jumpbag undo <id>`.

**Yellow mark or error code.** Read the explained code. Code 28 (no driver): Windows Update's optional updates, or the maker's site. Code 43 or 10 (device reported a problem or won't start): a rollback if an older version exists, otherwise a newer driver from the maker, otherwise the hardware. Code 22 (disabled): ask whether it was disabled on purpose.

**A touchpad, some keys, Fn keys or the keyboard backlight stopped working.** `get_devices` first: a problem device names the cause. If it lists none, ask whether the key or touchpad works in the firmware setup (UEFI/BIOS): if it fails there too, it's the hardware or a firmware setting, not Windows. Fn keys and the backlight usually need the PC maker's own service or app: look for a stopped or removed one with `get_services` and `get_installed_apps`. For a touchpad, check that it isn't turned off in Settings > Bluetooth & devices > Touchpad, or with its Fn key.

**Old drivers.** `get_devices` flags graphics, network, audio and Bluetooth drivers three or more years old. Newer ones from Windows Update or the maker often fix drops, crashes and sleep problems. Laptops: prefer the PC maker's support page (it matches the exact model).

**"A newer driver is on disk but not in use."** If it arrived since the last restart, restart first. Otherwise Windows didn't switch by itself: in Device Manager, open the device, Update driver, Search automatically for drivers. "Browse my computer, Let me pick" shows every version on the PC.

**Blue screens naming a driver.** See the bsod playbook; a rollback of that driver is often the quickest test.

## What rollback does

Like Device Manager's "Roll Back Driver": the installed package is exported to `%ProgramData%\JumpBag\driver-backups\<device>\<version>`, removed from the device and the driver store, and Windows installs the best remaining version (`fallbackIfRemoved` in `get_devices`). Undo reinstalls the exported package. When `fallbackIfRemoved` is newer than the installed driver, a rollback would move forward, so the action refuses. If `newerInStore` is set, the paragraph above says how to switch to the newer one. If it isn't, Windows ranks the newer one lower and never switches to it by itself. Then "Browse my computer, Let me pick" is the only way. Windows Update may offer the newer driver again; to stop that, the user can hide it with Microsoft's "Show or hide updates" tool or a device-installation policy.

## Without the model: `jumpbag drivers fix`

`jumpbag drivers fix` checks for devices with a problem and offers to roll each back to the previous driver still in the driver store (the display and network variants revert on their own if the screen or network is lost). It asks before each change, and every rollback can be undone with `jumpbag undo <id>`. Disabled devices, missing drivers and devices with no earlier driver get advice instead. Tell the person about it when a driver update has just broken something and they'd rather fix it themselves, or offline.
