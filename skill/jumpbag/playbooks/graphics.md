<!-- Use for: Find why graphics fail on Windows - the graphics driver stops responding and recovers, games or 3D apps crash or go black, DXGI_ERROR_DEVICE_REMOVED and other DirectX errors, a missing DirectX file (d3dx9_43.dll, d3dcompiler_43.dll, xinput1_3.dll, xaudio2_7.dll), "feature level" or "DirectX 12 is not supported" messages, artifacts, a hot or throttling GPU, a clean graphics driver install, and choosing which GPU an app uses on a laptop with two. For a blue screen use the bsod playbook, and for refresh rate, resolution or HDR the peripherals playbook. -->

# Graphics and DirectX

## Rules

- **Look first:** these tools are read-only. `get_crash_history` shows driver resets, NVIDIA's own errors and graphics blue screens. `get_devices` shows the driver, its age, and what a rollback would return to. `get_hardware_health` shows which apps crash, and in which file.
- **Match the times.** Ask when the game crashed or the screen went black, and compare that with `graphicsErrors`. An error at another time proves nothing.
- **Change one thing at a time,** then have the user play or work as before. Otherwise nobody knows what fixed it.
- **Drivers come from** NVIDIA, AMD, Intel or the PC maker. For a laptop, try the PC maker's version first.

## 1. What `get_crash_history` shows

| It shows | It means |
| --- | --- |
| `graphicsErrors` with `reset: true` | The driver stopped responding and was restarted. The GPU took longer than 2 seconds for one piece of work. One entry is one hang, and `events` counts what was logged for it |
| `graphicsErrors` with `reset: false` | NVIDIA's driver logged an error (13, 14 or 153) and didn't mention a restart. With a crash at the same time, treat it like a reset. With nothing at that time, leave it |
| Live kernel events 0x117, 0x141 | The same kind of hang, with a small dump. It may name more drivers |
| Live kernel event 0x142 | One app hung the GPU again and again, so Windows stopped it from using the GPU. Start with that app |
| Blue screen 0x116 | The driver hung and the restart failed, or it hung more than 5 times in a minute. Also read the bsod playbook |
| Blue screen 0x119 | The part of Windows that hands work to the GPU found a fatal error. Usually the driver. Also read the bsod playbook |

AMD's and Intel's drivers show up here only through Windows' own event (Display 4101). NVIDIA's also logs its own.

## 2. Driver resets, black screens and crashes in games

Work down the list and stop when it's fixed.

1. **One game or all of them?** Only one: update the game and check its files in its launcher. Clear the shader cache (step 5). Turn off its overlays, mods and frame generation. All of them: the driver or the hardware, so go on.
2. **Undo overclocks and undervolts** of the GPU, in MSI Afterburner, the NVIDIA app or AMD Software. Many cards are sold overclocked: lowering the core clock by 50 to 100 MHz is a good test. An unstable RAM profile (XMP or EXPO) crashes games too.
3. **Did it begin with a driver update?** Go back: `drivers.rollback-display device="<name>"` (Confirm). The screen goes black for a few seconds, and it reverts by itself if no display works. Otherwise install the newest driver.
4. **Clean install,** when an update and a rollback didn't help. Run `drivers.backup` first. NVIDIA: in the installer choose Custom, then "Perform a clean installation". AMD: the AMD Cleanup Utility, then the new driver. Display Driver Uninstaller (DDU, `Wagnardsoft.DisplayDriverUninstaller` in winget) goes further. It isn't made by a GPU maker, so offer it last. Download the new driver before you remove the old one.
5. **Clear the shader caches:** `storage.app-cache.clear app=directx`, and `app=nvidia` or `app=amd`. Games build them again, so the first start is slower.
6. **GPU scheduling:** if it's on, try `gaming.gpu-scheduling.disable` (Confirm, restart).
7. **Heat and power:** section 5. On a desktop, check that the card sits firmly and that each power plug is pushed in all the way. Use a separate cable for each plug, not a splitter.
8. **Still there** with a clean driver, no overclock and good temperatures: test the card in another PC, or another card in this one. Colored blocks or lines that show in the BIOS screen too don't come from Windows or the driver: try another cable and monitor, then suspect the card.

**Screen black or frozen right now:** Windows+Ctrl+Shift+B restarts the graphics driver. Open programs stay open.

**Don't change the `Tdr` values** in the registry (`TdrDelay`, `TdrLevel`), though many guides say so. Microsoft says they're only for driver developers. They hide the hang, and the PC freezes for longer.

## 3. DirectX errors

| Code | Name | What to do |
| --- | --- | --- |
| 0x887A0005 | DXGI_ERROR_DEVICE_REMOVED | The app lost the GPU: the driver was reset, updated or crashed. Section 2 |
| 0x887A0006 | DXGI_ERROR_DEVICE_HUNG | The GPU got stuck on the app's commands. In one game, the game is the likely cause. In several, section 2 |
| 0x887A0007 | DXGI_ERROR_DEVICE_RESET | The driver was reset after a bad command. The same as 0x887A0006 |
| 0x887A0020 | DXGI_ERROR_DRIVER_INTERNAL_ERROR | The driver failed. Update it or roll it back |
| 0x887A0004 | DXGI_ERROR_UNSUPPORTED | The GPU or its driver can't do what the app asks. Section 4 |
| 0x887A0001 | DXGI_ERROR_INVALID_CALL | A bug in the app, or an overlay or mod in it. Update the app and turn those off |

A game that reports an "out of video memory" error: `get_activity` while it runs shows the video memory for each app. Close the others, or lower the texture quality.

## 4. Missing DirectX files and feature levels

**A missing `d3dx9_43.dll`, `d3dx10_43.dll`, `d3dx11_43.dll`, `d3dcompiler_43.dll`, `xinput1_3.dll` or `xaudio2_7.dll`.** Older games need these add-on files. They were never part of Windows 10 or 11, so SFC and DISM can't bring them back, and neither can a newer DirectX. Microsoft's own installer adds them: `winget install --id Microsoft.DirectX --exact` (an app install, so ask first). It doesn't replace DirectX 12. **Never download a single DLL from a website.**

**A missing `d3d9.dll`, `d3d11.dll`, `d3d12.dll` or `dxgi.dll`.** These are part of Windows: repair playbook. A copy in the game's own folder belongs to a mod or an overlay. Rename that one to test.

**"DirectX 12 is not supported", or a missing feature level.** DirectX 12 is part of Windows, but the feature level depends on the GPU and its driver. Read both:

```
dxdiag /whql:off /t "$env:TEMP\dxdiag.txt"
```

This takes up to a minute and returns before the file is there. Then read `Feature Levels`, `Driver Model`, `Hardware Scheduling` and the `DxDiag Notes`.

- The GPU has the level on paper, but it isn't listed: the driver is old or is Microsoft's basic one. Install the maker's driver.
- The card is named "Microsoft Basic Display Adapter": no graphics driver is installed. `get_devices` says why.
- A laptop with two GPUs: the app may run on the weaker one. Section 6.
- The GPU doesn't have the level: only a DirectX 11 mode in the game or another GPU helps.

## 5. Temperature, throttling and power

NVIDIA: `get_activity` **while the game runs**. `nvidia` shows the temperature, the power, what slows the card down now, and for how many seconds heat or the power supply did so since the driver started. Those totals help after the game is closed too. For more detail: `nvidia-smi -q -d TEMPERATURE,PERFORMANCE,POWER`.

- `heat` (`HW Thermal Slowdown` or `SW Thermal Slowdown`): it's too hot and slows down. Clean the fans and vents. On a laptop, raise the back and use the maker's performance mode.
- `power supply` (`HW Power Brake Slowdown`): the power supply or the cable is holding it back.
- `power limit` (`SW Power Cap`) under load is normal: the card is at its power limit.
- `GPU Slowdown Temp` is this card's own limit. Compare with that, not with a number from a forum.

For AMD and Intel, Windows has no such command. AMD Software, Intel Graphics Software and Task Manager (Performance, GPU) show the temperature. JumpBag doesn't read it.

## 6. Which GPU an app uses

The user can choose it in Settings, System, Display, Graphics. To set it with undo:

1. Read `HKCU\Software\Microsoft\DirectX\UserGpuPreferences` with `query_registry`. Each value's name is the full path of an app, and its text is a list such as `GpuPreference=2;`.
2. `registry.user-value.set path="HKCU\Software\Microsoft\DirectX\UserGpuPreferences" name="<full path of the exe>" type=String value="GpuPreference=2;"` (Confirm). 0 lets Windows choose, 1 is the power-saving GPU, 2 is the fast one.
3. If the app already has a value, keep its other parts, such as `AppStatus=0;`, and change only `GpuPreference`.
4. Restart the app. `get_activity` shows which GPU is busy.

On a desktop, check the cable first: a monitor plugged into the motherboard uses the processor's GPU, not the card.
