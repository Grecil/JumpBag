# Everyday settings

These are small settings that people often ask about. They cover updates that restart the PC, the time zone and clock, keyboard layouts and the Print Screen key.

The tool is `get_everyday_settings`, or `jumpbag settings` in a terminal. The actions are in the **updates**, **time** and **keyboard** packs. The agent's instructions are in the **settings** playbook.

## get_everyday_settings

| Section | What it shows |
| --- | --- |
| `updates` | Active hours, and whether Windows changes them by itself. Restart reminders, a waiting restart, and a pause with its end date. The policy that stops automatic restarts, and any other update policy. Those are why Settings says "managed by your organization" |
| `time` | The time zone's id, name and UTC offset. "Set time zone automatically" (the tzautoupdate service) and the location access it needs. "Set time automatically" and the time server |
| `keyboard` | Whether Print Screen opens the Snipping Tool, and whether that's Windows' default or someone set it. Each language in order, with its keyboards by id and name |

To find a keyboard layout, use `find_layout="..."` (`jumpbag settings --find-layout dvorak`). It searches the layouts that Windows has (`HKLM\...\Keyboard Layouts`) and returns ids that you can pass to `keyboard.layout.add`.

## The packs

| Action | Tier | Notes |
| --- | --- | --- |
| `updates.active-hours.set start end` | Auto + undo | Hours from 0 to 23, up to 18 hours long. The range can cross midnight. It turns automatic active hours off |
| `updates.restart-notifications.enable` | Auto + undo | "Notify me when a restart is required" |
| `updates.auto-restart.prevent` | Confirm + undo | The `NoAutoRebootWithLoggedOnUsers` policy |
| `updates.pause weeks` | Confirm + undo | 1 to 5 weeks, with the values that Settings writes. Undo resumes updates |
| `updates.automatic.disable` | Confirm + undo | The `NoAutoUpdate` policy, which is a `security` hazard. You can still install updates from Settings. Undo removes the policy |
| `time.zone.set id` | Auto + undo | A Windows time zone id. It refuses while Windows sets the zone automatically |
| `time.auto-zone.enable` / `.disable` | Auto + undo | Changes the start type of tzautoupdate, as Settings does. Manual is on, Disabled is off |
| `time.sync.now` | Confirm, no undo | `w32tm /resync`. It refuses if "Set time automatically" is off or the Windows Time service is disabled |
| `keyboard.layout.add language [layout]` | Auto + undo | A new language goes to the end of the list. The display language never changes |
| `keyboard.layout.remove layout [language]` | Auto + undo | Won't remove the last keyboard, or the last one of the first language |
| `keyboard.print-screen.snipping.disable` / `.enable` | Auto + undo | Takes effect the next time you sign in |

The engine refuses a bad value before it changes anything. That means active hours longer than 18 hours, an unknown time zone, or a keyboard that isn't in the list.

## How it works

Keyboard changes go through Windows' International module (`Get-WinUserLanguageList`, `Set-WinUserLanguageList`). The engine's `Edit-KeyboardLayout` works out the change and keeps each language's other settings. On undo, it puts back the exact list it saved, including input methods such as Japanese.

Update and clock settings go where Settings keeps them: `HKLM\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings`, and the registry keys of the tzautoupdate and W32Time services. JumpBag saves each value by name. Undo removes the ones that didn't exist before.

A registry change may create parent keys on the way, such as `Policies\Microsoft\Windows\WindowsUpdate`. Undo removes them again if they're empty. This applies to every `set_registry` action and to the registry pack.
