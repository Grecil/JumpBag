# Settings map

Where common settings live. **Always read the current value first**: builds differ, and a value that is missing means Windows is using its default.

Columns: the key, the value name, the type, what the values mean, and when the change applies (see [structure](structure.md#when-a-change-takes-effect)). "Explorer" means after restarting Explorer or signing out.

## File Explorer

Key: `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced`

| Value | Type | Meaning | Applies |
| --- | --- | --- | --- |
| `HideFileExt` | DWord | 0 shows file extensions, 1 hides them | Refresh (F5) |
| `Hidden` | DWord | 1 shows hidden files, 2 hides them | Refresh |
| `ShowSuperHidden` | DWord | 1 shows protected system files. Only for troubleshooting | Refresh |
| `LaunchTo` | DWord | 1 opens to This PC, 2 to Home (Quick access), 3 to Downloads | New windows |
| `Start_TrackDocs` | DWord | 0 stops recording recently opened files | Explorer |

Classic right-click menu on Windows 11: create the key `HKCU\Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32` with an empty *(Default)* value (`name=(default) type=String value=`). It applies after an Explorer restart. Undo removes it, and the modern menu returns.

## Taskbar and Start (Windows 11)

Key: `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced`

| Value | Type | Meaning | Applies |
| --- | --- | --- | --- |
| `TaskbarAl` | DWord | 0 aligns the taskbar left, 1 centers it | Immediately |
| `ShowTaskViewButton` | DWord | 0 hides the Task View button | Immediately |
| `ShowSecondsInSystemClock` | DWord | 1 shows seconds in the clock (recent builds) | Immediately |
| `TaskbarDa` | DWord | Widgets button. Recent builds block writes (UCPD), so use Settings | – |

- **End task on the taskbar menu:** `...\Explorer\Advanced\TaskbarDeveloperSettings`, value `TaskbarEndTask` = 1 (DWord, Windows 11 23H2 and later).
- **Web results in Start search:** `HKCU\Software\Policies\Microsoft\Windows\Explorer`, value `DisableSearchBoxSuggestions` = 1 (DWord) removes them. Applies after an Explorer restart.

## Appearance

| Key | Value | Type | Meaning | Applies |
| --- | --- | --- | --- | --- |
| `HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize` | `AppsUseLightTheme` | DWord | 0 dark apps, 1 light | Immediately (most apps) |
| same | `SystemUsesLightTheme` | DWord | 0 dark taskbar and Start, 1 light | Immediately |
| same | `EnableTransparency` | DWord | 0 turns transparency off | Immediately |
| `HKCU\Software\Microsoft\Windows\DWM` | `ColorPrevalence` | DWord | 1 uses the accent color on title bars | Immediately |


## Mouse, keyboard and menus

All of these are **String** values that contain numbers, and they apply after signing out.

| Key | Value | Meaning |
| --- | --- | --- |
| `HKCU\Control Panel\Mouse` | `MouseSpeed`, `MouseThreshold1`, `MouseThreshold2` | All three `0` turn off "Enhance pointer precision" (mouse acceleration). The defaults are `1`, `6`, `10` |
| `HKCU\Control Panel\Keyboard` | `KeyboardDelay` | `0` (shortest) to `3` (longest) before keys repeat |
| same | `KeyboardSpeed` | `0` (slowest) to `31` (fastest) repeat rate |
| same | `InitialKeyboardIndicators` | `2` turns Num Lock on at sign-in for this user |
| `HKCU\Control Panel\Desktop` | `MenuShowDelay` | Milliseconds before menus open; the default is `400` |

## Startup and sign-in

| Key | Value | Type | Meaning | Applies |
| --- | --- | --- | --- | --- |
| `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Serialize` | `StartupDelayInMSec` | DWord | 0 removes Windows' delay before launching startup apps (the key may not exist yet) | Next sign-in |
| `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System` | `VerboseStatus` | DWord | 1 shows detailed status messages during sign-in and shutdown, useful for slow boots | Next sign-in |
| `HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Power` | `HiberbootEnabled` | DWord | Fast Startup: 1 on, 0 off. It only works when hibernation is on | Next shutdown |

Startup programs (the Run keys and `StartupApproved`): **use the startup pack**, not raw edits.

## Notifications, Game Bar and gaming

| Key | Value | Type | Meaning | Applies |
| --- | --- | --- | --- | --- |
| `HKCU\Software\Microsoft\Windows\CurrentVersion\PushNotifications` | `ToastEnabled` | DWord | 0 turns off notification pop-ups | Sign-out |
| `HKCU\System\GameConfigStore` | `GameDVR_Enabled` | DWord | 0 turns off background game recording | Next game launch |
| `HKCU\Software\Microsoft\Windows\CurrentVersion\GameDVR` | `AppCaptureEnabled` | DWord | 0 turns off Game Bar capture | Next game launch |
| `HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers` | `HwSchMode` | DWord | Hardware-accelerated GPU scheduling: 2 on, 1 off. Needs GPU and driver support | Reboot |
| `HKCU\Software\Microsoft\DirectX\UserGpuPreferences` | the app's full path | String | Which GPU an app uses: `GpuPreference=1;` power saving, `2;` high performance, `0;` Windows chooses. Keep the other parts of an existing value | Next start of the app |

VBS and Memory Integrity (`...\Control\DeviceGuard`) are hazard keys: the plan names them and asks first. Memory Integrity also has its own Confirm-tier actions in the compatibility pack.

## Developer settings

| Key | Value | Type | Meaning | Applies |
| --- | --- | --- | --- | --- |
| `HKLM\SYSTEM\CurrentControlSet\Control\FileSystem` | `LongPathsEnabled` | DWord | 1 allows paths longer than 260 characters for apps that opt in (Git, Node, Python) | New processes |
| `HKCU\Environment` | any variable name | String or ExpandString | User environment variables | New processes |
| `HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment` | any variable name | String or ExpandString | Machine environment variables (`windir`, `SystemRoot`, `ComSpec`, `PATHEXT` are hazards: programs can stop starting) | New processes |

For `Path`, use the dev pack so `%VARIABLES%` stay intact. If editing by hand, don't read `Path` with `Get-ItemProperty`, because PowerShell expands `%VARIABLES%` when reading and writing it back loses them. Read the raw value with `(Get-Item HKCU:\Environment).GetValue('Path', $null, 'DoNotExpandEnvironmentNames')` or `reg query`, add to it, and write it back as the same type (usually ExpandString). Never replace it with a single folder.

## Windows Update and privacy policies

These are policies, so they override Settings, and a managed PC may reset them.

| Key | Value | Type | Meaning |
| --- | --- | --- | --- |
| `HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU` | `NoAutoRebootWithLoggedOnUsers` | DWord | 1: no automatic restart while someone is signed in |
| `HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate` | `ExcludeWUDriversInQualityUpdate` | DWord | 1: Windows Update stops installing drivers (useful when you pin a GPU driver) |
| `HKLM\SOFTWARE\Policies\Microsoft\Windows\DataCollection` | `AllowTelemetry` | DWord | Diagnostic data level. 0 is only honored on Enterprise and Education; Home and Pro stay at 1 (Required) |
| `HKCU\Software\Policies\Microsoft\Windows\WindowsAI` | `DisableAIDataAnalysis` | DWord | 1 turns off Recall snapshots (Copilot+ PCs) |
| `HKCU\Software\Policies\Microsoft\Windows\WindowsCopilot` | `TurnOffWindowsCopilot` | DWord | 1 turned off the older built-in Copilot. Newer builds ship Copilot as an app; uninstall it instead |

## Read-only places (look, don't edit)

| Where | What it tells you | Edit with instead |
| --- | --- | --- |
| `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall` (plus `WOW6432Node` and HKCU) | Installed apps | Settings, Apps, or winget |
| `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\<.ext>\UserChoice` | The default app for a file type. It is hash-protected, and writing it doesn't work | Settings, Default apps |
| `HKLM\SYSTEM\CurrentControlSet\Services\<name>` | Service start type (`Start`: 2 auto, 3 manual, 4 disabled) | `services.start-type.set` |
| `HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces` | IP settings per adapter | `network.dns.servers.set`, `network.dns.automatic`, `network.ip.automatic` |
| `HKCU\Software\Microsoft\Windows\CurrentVersion\Lxss` | WSL distros and their disk locations | `wsl` commands, or the `wsl` pack (`wsl.distro.move`, `wsl.default.set`) |
| `HKLM\SYSTEM\CurrentControlSet\Control\Terminal Server` (`fDenyTSConnections`) | Whether Remote Desktop is on | Settings, System, Remote Desktop |
| `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion` (`DisplayVersion`, `CurrentBuild`, `UBR`) | The exact Windows version | Nothing to edit |
