---
name: windows-peripherals
description: Fix display, sound and printer problems on Windows - a monitor stuck at 60 Hz or the wrong resolution, HDR on or off, scaling, no sound or the wrong speaker, a microphone that works in one app but not in calls, stuck print jobs, an offline printer, and the default printer. Uses read-only tools to find the cause and reversible actions to fix it. Use when the user mentions their screen, monitor, refresh rate, HDR, speakers, headset, microphone, Teams/Zoom/Discord audio, or a printer.
---

# Displays, audio and printers

## Rules

- **Look first:** `get_displays`, `get_audio_devices`, `get_printers`. They're read-only and flag the usual problems.
- **Changes go through the packs**, with the previous setting saved for undo (`agent undo <id>`):
  - `display.refresh-rate.set display="<name>" hz=<rate>` and `display.hdr.set display="<name>" state=on|off`: Auto + undo. A "Keep these display settings?" prompt appears on screen; tell the user to choose **Yes** if the screen looks right. Without a Yes within 15 seconds (for example because the screen went black) the old setting comes back by itself. Only rates the display reports are accepted.
  - `audio.default.set device="<name>" direction=playback|recording role=all|apps|calls`: Auto + undo.
  - `printers.default.set printer="<name>"`: Auto + undo; it also stops Windows from switching the default by itself.
  - `printers.queue.clear [printer="<name>"]`: Confirm, irreversible (the documents have to be printed again).
- Use names exactly as the tools show them. Device and document names aren't collected beyond what the tools report.

## Displays

| Finding | What to do |
| --- | --- |
| Runs below its best refresh rate (a 144 Hz monitor at 60 Hz) | `display.refresh-rate.set` to the highest rate listed. If the rate isn't listed, the cable or port can't carry it: DisplayPort, or HDMI 2.0 or later, and the monitor's own menu setting (sometimes "overclock" or a DisplayPort version) |
| Below native resolution (blurry) | Native resolution in Settings, System, Display, then scaling for size |
| HDR available but off | Optional: `display.hdr.set state=on` for HDR video and games; turn it off again if the desktop looks washed out |
| Flicker, black screens, the GPU driver restarting | windows-drivers skill (driver age and rollback) and windows-bsod (TDR crashes) |

## Audio

| Symptom | Likely cause | Fix |
| --- | --- | --- |
| Headset or mic works in one app, not in calls | Calls use a different device (`get_audio_devices` flags it) | `audio.default.set ... role=all` to use one device everywhere |
| No sound at all | No active playback device, a disabled one, or the wrong default | Enable it in Settings, System, Sound, All sound devices; then `audio.default.set` |
| Sound from the wrong speaker after plugging in | The new device became the default | `audio.default.set` back, `role=apps` |
| Bluetooth headset sounds mono and muffled, worse in calls | The hands-free mode (`connection: "Bluetooth hands-free"`) is in use: any app opening the headset's microphone switches it | Default playback to the headset's stereo device and use another microphone; or turn off "Hands-free telephony" in its Services, losing its mic. `get_audio_devices` flags it |
| Dull sound | A low mix format (`sampleRate` under 32000) | Device Properties, Advanced, Format: 48000 Hz |
| Microphone silent in every app | Microphone access off in privacy settings (`microphoneAccess`) | Settings, Privacy & security, Microphone |
| Microphone "in use" or busy | Another app holds it (`microphoneInUseBy`) | Close that app |
| No stereo, both ears the same | Mono audio on (`monoAudio`) | Settings, Accessibility, Audio |
| Music goes quiet during calls | Communications ducking (`callDucking`) | Sound control panel, Communications tab, "Do nothing" |
| Crackling, dropouts | Often a driver holding the CPU too long (DPC latency; Wi-Fi, graphics and storage drivers are usual suspects), or audio enhancements | Try with enhancements off (device Properties); update or roll back the audio, Wi-Fi and graphics drivers (windows-drivers skill). Measuring DPC latency needs LatencyMon or a WPR trace; the agent doesn't measure it |
| Device missing entirely | Driver problem | `get_devices`, windows-drivers skill |

Apps can also choose their own device: Settings, System, Sound, Volume mixer. `get_audio_devices` also shows each device's mix format, connection (built-in, USB, HDMI, Bluetooth stereo or hands-free, virtual) and whether its enhancements are off.

## Printers

| Finding | What to do |
| --- | --- |
| Stuck jobs block the queue | `printers.queue.clear printer="<name>"` (Confirm; documents must be printed again) |
| Printer set to work offline | Untick "Use printer offline" in its queue window; check it's on and on the same network |
| Spooler not running | It's needed to print; if it keeps stopping, a printer driver is usually crashing it: remove unused printers and update the driver from the maker |
| The default printer keeps changing | "Let Windows manage my default printer" is on; `printers.default.set` turns it off and sets the one the user wants |
| Not found on the network | Same Wi-Fi network as the PC (not a guest network), and add it by IP address in Settings, Bluetooth & devices, Printers & scanners |
