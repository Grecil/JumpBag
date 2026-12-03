# Everyday settings

Single settings people often ask about: Windows restarting on its own for updates, the time zone and clock, keyboard layouts and the Print Screen key. There's one read-only tool, `get_everyday_settings` (`jumpbag settings`), three packs (**updates**, **time**, **keyboard**) and the **settings** playbook.

## get_everyday_settings

| Section | What it shows |
| --- | --- |
| `updates` | Active hours and whether they adjust automatically, restart reminders, a restart waiting, a pause and when it ends, the no-auto-restart policy, and any Windows Update policies (why Settings says "managed by your organization") |
| `time` | Time zone id, name and UTC offset; "Set time zone automatically" (the tzautoupdate service) and the location access it needs; "Set time automatically" and the time server |
| `keyboard` | Whether Print Screen opens the Snipping Tool (and whether that is Windows' default or was set); each language in preference order with its keyboards, by id and name |

`find_layout="..."` (`jumpbag settings --find-layout dvorak`) searches the keyboard layouts Windows has (HKLM\...\Keyboard Layouts) and returns ids ready for `keyboard.layout.add`.

## The packs

| Action | Tier | Notes |
| --- | --- | --- |
| `updates.active-hours.set start end` | Auto + undo | 0-23, up to 18 hours, may wrap past midnight; turns off automatic active hours |
| `updates.restart-notifications.enable` | Auto + undo | "Notify me when a restart is required" |
| `updates.auto-restart.prevent` | Confirm | `NoAutoRebootWithLoggedOnUsers` policy |
| `updates.pause weeks` | Confirm | 1-5 weeks, the values Settings writes; undo resumes |
| `updates.automatic.disable` | Confirm | `NoAutoUpdate` policy (a `security` hazard); installing from Settings still works; undo removes it |
| `time.zone.set id` | Auto + undo | Windows time zone id; refused while the zone is set automatically |
| `time.auto-zone.enable` / `.disable` | Auto + undo | tzautoupdate start type (Manual = on, Disabled = off), as Settings does |
| `time.sync.now` | Confirm | `w32tm /resync`; refused when "Set time automatically" is off or Windows Time is disabled |
| `keyboard.layout.add language [layout]` | Auto + undo | A new language goes to the end; the display language never changes |
| `keyboard.layout.remove layout [language]` | Auto + undo | Never the first language's last keyboard or the last keyboard |
| `keyboard.print-screen.snipping.disable` / `.enable` | Auto + undo | Takes effect at the next sign-in |

Keyboard changes go through Windows' International module (`Get-WinUserLanguageList`, `Set-WinUserLanguageList`), which joins the Windows modules the engine imports. The engine provides `Edit-KeyboardLayout`: it works out the change (refusing the cases above), keeps each language's other settings, and puts a saved list back exactly on undo, including input methods such as Japanese.

Update and clock settings are written where Settings keeps them (`HKLM\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings`, the tzautoupdate and W32Time service keys); captures save the values by name, and undo removes the ones that didn't exist before.

Undoing a registry write also removes empty parent keys the change created along the way (such as `Policies\Microsoft\Windows\WindowsUpdate`), for set_registry tweaks and the registry pack.

The engine refuses, before changing anything, active hours over 18 hours, an unknown time zone id, and removing a keyboard that isn't in the list.
