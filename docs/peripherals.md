# Displays, audio, cameras, Bluetooth and printers

## Read-only tools

| MCP tool | Command | What it reports |
| --- | --- | --- |
| `get_displays` | `jumpbag displays` | Active displays (QueryDisplayConfig and EnumDisplaySettings): name, connection, resolution and native resolution, refresh rate and the rates available at this resolution, scaling, HDR support and state |
| `get_audio_devices` | `jumpbag audio` | Playback and recording endpoints (MMDevice API) with state, the default device for apps, and the default for calls |
| `get_camera` | `jumpbag camera` | Each camera and its state, the camera privacy switches, a policy that turns cameras off, and which apps are using the camera now |
| `get_bluetooth` | `jumpbag bluetooth` | The adapter and driver, whether Bluetooth is on or blocked, airplane mode, the support service, and paired devices with their connection and battery |
| `get_printers` | `jumpbag printers` | Printers with status, the default and whether Windows manages it, queued and stuck jobs with each document and owner, the spooler |

## Changes

| Action | Tier | How | Safety |
| --- | --- | --- | --- |
| `display.refresh-rate.set` | Auto + undo | `set_display`: ChangeDisplaySettingsEx, tested first with CDS_TEST, only with rates the display reports | `display_confirmed`: "Keep these display settings?"; without a Yes in 15 s it's reverted |
| `display.hdr.set` | Auto + undo | `set_display`: DisplayConfigSetDeviceInfo (advanced colour state) | `display_confirmed` |
| `audio.default.set` | Auto + undo | `set_audio_default`: IPolicyConfig, as Sound settings does | Both defaults saved by device id |
| `printers.default.set` | Auto + undo | Win32_Printer SetDefaultPrinter, and LegacyDefaultPrinterMode = 1 so it sticks | Previous default and setting saved |
| `printers.queue.clear` | Confirm, irreversible | Remove-PrintJob, restarting the spooler for jobs stuck deleting | Spool files under System32 are never deleted directly |

`set_display` and `set_audio_default` are declarative blocks like `set_registry`: the core captures, applies, verifies and restores, so no pack script is involved.

### Why a person confirms display changes

A display fed a mode it can't show goes black while Windows still counts it as attached, so no automatic check can tell. `display_confirmed` asks the person in front of it, the way Windows' own display settings do: only "Yes" keeps the change; "No", no answer, or no desktop to show the question on, reverts it. A "No" is final: the engine doesn't ask again (`CheckResult.Definite`). Display changes must use this check; the validator refuses others.

## Testing

The confirmation prompt stays on top without taking keyboard focus, so typing elsewhere can't answer it.

Unit tests cover the findings, the validation rules for both blocks, and that a definite failure is checked once. Tests also read the machine's real displays, audio devices and printers, and check that unsupported refresh rates and unknown devices are refused before anything changes.
