# Displays, audio, cameras, Bluetooth and printers

## Read-only tools

| MCP tool | Command | What it reports |
| --- | --- | --- |
| `get_displays` | `jumpbag displays` | Each display's name, connection, resolution and native resolution (or the largest one offered, if the display doesn't name its own), refresh rate, the rates it can use at this resolution, scaling, and HDR support |
| `get_audio_devices` | `jumpbag audio` | Playback and recording devices and their state, the default for apps, and the default for calls |
| `get_camera` | `jumpbag camera` | Each camera and its state, the camera privacy switches, a policy that turns cameras off, and the apps that use the camera now |
| `get_bluetooth` | `jumpbag bluetooth` | The adapter and driver, whether Bluetooth is on or blocked, airplane mode, the support service, and paired devices with their connection and battery |
| `get_printers` | `jumpbag printers` | Printers and their status, the default and whether Windows manages it, waiting and stuck jobs with each document and owner, and the spooler |

## Changes

| Action | Tier | How | Safety |
| --- | --- | --- | --- |
| `display.refresh-rate.set` | Auto + undo | `ChangeDisplaySettingsEx`. It accepts only rates that the display reports, and tests them first (`CDS_TEST`) | It asks "Keep these display settings?" and reverts after 15 seconds without a Yes |
| `display.hdr.set` | Auto + undo | `DisplayConfigSetDeviceInfo` | The same question |
| `audio.default.set` | Auto + undo | `IPolicyConfig`, as Sound settings does | It saves both defaults by device id |
| `printers.default.set` | Auto + undo | `SetDefaultPrinter`, and `LegacyDefaultPrinterMode` = 1 so that Windows keeps it | It saves the old default and setting |
| `printers.queue.clear` | Confirm, no undo | `Remove-PrintJob`. It restarts the spooler for jobs that are stuck while deleting | It never deletes spool files in System32 directly |

The display and audio actions have no scripts. Their manifests use `set_display` and `set_audio_default`, which work like `set_registry`. The core saves, applies, checks and restores the setting.

### Why a person confirms display changes

If a display can't show a mode, it goes black, but Windows still counts it as attached. No automatic check can tell. So `display_confirmed` asks the person at the PC, as Windows' own display settings do.

Only Yes keeps the change. No, no answer, or no desktop to show the question on reverts it. A No is final, and the engine doesn't ask again. The question stays on top but doesn't take the keyboard, so typing in another window can't answer it.

Every `set_display` action must use this check. The validator refuses any other.

## Testing

Unit tests cover the findings, the validation rules for both blocks, and that a No is asked only once. Tests also read the real displays, audio devices and printers of the PC. They check that JumpBag refuses an unsupported refresh rate or an unknown device before anything changes.
