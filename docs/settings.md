# Everyday settings

Single settings people often ask about, shipped beside the phases ([demand.md](demand.md)): Windows restarting on its own for updates, the time zone and clock, keyboard layouts and the Print Screen key. There's one read-only tool, `get_everyday_settings` (`agent settings`), three packs (**updates**, **time**, **keyboard**) and the **windows-settings** skill.

## get_everyday_settings

| Section | What it shows |
| --- | --- |
| `updates` | Active hours and whether they adjust automatically, restart reminders, a restart waiting, a pause and when it ends, the no-auto-restart policy, and any Windows Update policies (why Settings says "managed by your organization") |
| `time` | Time zone id, name and UTC offset; "Set time zone automatically" (the tzautoupdate service) and the location access it needs; "Set time automatically" and the time server |
| `keyboard` | Whether Print Screen opens the Snipping Tool (and whether that is Windows' default or was set); each language in preference order with its keyboards, by id and name |

`find_layout="..."` (`agent settings --find-layout dvorak`) searches the keyboard layouts Windows has (HKLM\...\Keyboard Layouts) and returns ids ready for `keyboard.layout.add`.

## The packs

| Action | Tier | Notes |
| --- | --- | --- |
| `updates.active-hours.set start end` | Auto + undo | 0-23, up to 18 hours, may wrap past midnight; turns off automatic active hours |
| `updates.restart-notifications.enable` | Auto + undo | "Notify me when a restart is required" |
| `updates.auto-restart.prevent` | Confirm | `NoAutoRebootWithLoggedOnUsers` policy |
| `updates.pause weeks` | Confirm | 1-5 weeks, the values Settings writes; undo resumes |
| `time.zone.set id` | Auto + undo | Windows time zone id; refused while the zone is set automatically |
| `time.auto-zone.enable` / `.disable` | Auto + undo | tzautoupdate start type (Manual = on, Disabled = off), as Settings does |
| `time.sync.now` | Confirm | `w32tm /resync`; refused when "Set time automatically" is off or Windows Time is disabled |
| `keyboard.layout.add language [layout]` | Auto + undo | A new language goes to the end; the display language never changes |
| `keyboard.layout.remove layout [language]` | Auto + undo | Never the first language's last keyboard or the last keyboard |
| `keyboard.print-screen.snipping.disable` / `.enable` | Auto + undo | Takes effect at the next sign-in |

Keyboard changes go through Windows' International module (`Get-WinUserLanguageList`, `Set-WinUserLanguageList`), which joins the trusted modules the engine imports. Its list objects can't be changed from the ConstrainedLanguage session, so the engine provides `Edit-KeyboardLayout`: it works out the change (refusing the cases above), keeps each language's other settings, and puts a saved list back exactly on undo, including input methods such as Japanese.

Update and clock settings are written where Settings keeps them (`HKLM\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings`, the tzautoupdate and W32Time service keys); captures save the values by name, and undo removes the ones that didn't exist before.

## Tested

- The report matches this PC: India Standard Time, automatic time zone off with location on, two languages with three keyboards, active hours 8 to 2, Print Screen opening the Snipping Tool by default.
- Every action ran live on this PC and was undone straight away; the saved state came back identical each time:
  - `updates.active-hours.set start=9 end=1`, including removing the automatic-hours value that didn't exist before;
  - `updates.restart-notifications.enable`, `updates.pause weeks=1` (Settings data showed the pause until a week later), `updates.auto-restart.prevent` (shown as a policy while on; undo removes the policy keys it created);
  - `time.zone.set id=UTC`, `time.auto-zone.enable`, and `time.sync.now` (synced with time.windows.com);
  - `keyboard.layout.add` of US-International under English (US), and of German as a new language (added at the end, the display language untouched); `keyboard.print-screen.snipping.disable`.
- The live runs found three bugs, now fixed with tests:
  - Windows returns the language list as one object, and the capture treated it as one language, so verify and undo failed. A test now runs the real capture in the constrained session and compares it with the registry.
  - Undoing a registry write removed the key it created but not empty parent keys created along the way (`Policies\Microsoft\Windows\WindowsUpdate`). Captures now record the deepest key that existed, and undo removes empty keys down to it, for set_registry tweaks and the registry pack.
  - Journal ids use local time, so an entry made while the zone was UTC sorted hours too early. The journal now lists by each change's absolute start time.
- Guards in the engine, without changing anything: active hours over 18 hours, an unknown time zone id, and removing a keyboard that isn't in the list.
