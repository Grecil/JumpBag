# Displays, audio and printers (phase 5b)

## Read-only tools

| MCP tool | Command | What it reports |
| --- | --- | --- |
| `get_displays` | `jumpbag displays` | Active displays (QueryDisplayConfig and EnumDisplaySettings): name, connection, resolution and native resolution, refresh rate and the rates available at this resolution, scaling, HDR support and state |
| `get_audio_devices` | `jumpbag audio` | Playback and recording endpoints (MMDevice API) with state, the default device for apps, and the default for calls |
| `get_printers` | `jumpbag printers` | Printers with status, the default and whether Windows manages it, queued and stuck jobs (document names aren't collected), the spooler |

## Changes

| Action | Tier | How | Safety |
| --- | --- | --- | --- |
| `display.refresh-rate.set` | Auto + undo | `set_display`: ChangeDisplaySettingsEx, tested first with CDS_TEST, only with rates the display reports | `display_confirmed`: "Keep these display settings?"; without a Yes in 15 s it's reverted |
| `display.hdr.set` | Auto + undo | `set_display`: DisplayConfigSetDeviceInfo (advanced colour state) | `display_confirmed` |
| `audio.default.set` | Auto + undo | `set_audio_default`: IPolicyConfig, as Sound settings does | Both defaults saved by device id |
| `printers.default.set` | Auto + undo | Win32_Printer SetDefaultPrinter, and LegacyDefaultPrinterMode = 1 so it sticks | Previous default and setting saved |
| `printers.queue.clear` | Confirm, irreversible | Remove-PrintJob, restarting the spooler for jobs stuck deleting | Spool files under System32 are never deleted directly (Never list) |

`set_display` and `set_audio_default` are declarative blocks like `set_registry`: the core captures, applies, verifies and restores, so no pack script is involved.

### Why a person confirms display changes

A display fed a mode it can't show goes black while Windows still counts it as attached, so no automatic check can tell. `display_confirmed` asks the person in front of it, the way Windows' own display settings do: only "Yes" keeps the change; "No", no answer, or no desktop to show the question on, reverts it. A "No" is final: the engine doesn't ask again (`CheckResult.Definite`). Display changes must use this check; the validator refuses others.

## Testing

Live test (2026-11-23, a laptop's built-in display): `display.hdr.set state=on` showed the prompt, was kept with Yes, verified by the display, and undone; repeated twice. The prompt was then changed to stay on top without taking keyboard focus, so typing elsewhere can't answer it. With the new prompt left unanswered, the change was reverted after 15 seconds and the display was confirmed back in its saved state (16 seconds in all, asked once).

Unit tests cover the findings, the validation rules for both blocks, and that a definite failure is checked once. Tests also read this machine's real displays, audio devices and printers, and check that unsupported refresh rates and unknown devices are refused before anything changes. Real changes (a refresh rate, HDR, a default device) are tried on a willing owner's PC, with undo afterwards.
