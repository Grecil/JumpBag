<!-- Use for: Change single everyday Windows settings people often ask about, with undo - Windows restarting on its own for updates (active hours, a warning first, never while signed in, pausing updates for a few weeks), the wrong time zone or a clock that is minutes off, "Set time zone automatically" picking the wrong zone, keyboard layouts (adding US-International, Dvorak or another language's keyboard, removing a keyboard that switches by accident with Win+Space or Alt+Shift, typed characters suddenly wrong such as @ and " swapped), and the Print Screen key opening the Snipping Tool instead of copying the screen. Use when the user mentions update restarts, active hours, pausing updates, the time zone, the clock, keyboard layouts or input languages, or the Print Screen key. -->

# Everyday settings

## Rules

- **Look first:** `get_everyday_settings` (read-only). It shows active hours, restart reminders, a pending restart, a pause, Windows Update policies, the time zone and automatic time settings, the Print Screen setting, and every language with its keyboards. `find_layout="dvorak"` searches the layouts Windows has and gives the id to add.
- **Changes go through the packs below.** Each saves the previous state, so `jumpbag undo <entry>` puts it back.
- Explain the trade-off before pausing updates or setting the no-restart policy: security fixes wait, and the policy makes Settings say "managed by your organization".

## Windows restarts for updates

| Want | Action |
| --- | --- |
| No restarts while I'm usually working | `updates.active-hours.set start=8 end=23` (0-23, up to 18 hours, may run past midnight). Turns off automatic active hours |
| A warning before it restarts | `updates.restart-notifications.enable` |
| Never restart on its own while I'm signed in | `updates.auto-restart.prevent` (Confirm). A policy; updates still install and finish at the next restart the user starts. Say they should still restart every few days |
| No updates for a while (deadline, trip, a bad update going round) | `updates.pause weeks=1..5` (Confirm). Undo resumes at once. After the pause, Windows installs what's waiting before it can pause again |
| Updates never install by themselves (a test bench, a machine that must not change) | `updates.automatic.disable` (Confirm, a `security` hazard). The "Configure Automatic Updates: Disabled" policy; checking and installing from Settings still works and the user must do it regularly. Turning the update services off instead doesn't last. Prefer a pause when it's for a while |

- A restart already scheduled shows in Settings > Windows Update; "Restart now" or picking a time there is the user's step.
- `updates.policies` lists Windows Update policies already set (by the organization, or by tweak tools). Policies from work or school management aren't changed here (group-policy playbook).
- Blocking or removing one specific update isn't covered. Removing an update that broke something is the repair playbook's job.

## Time zone and clock

| Problem | Do |
| --- | --- |
| Wrong time zone | `time.auto-zone.disable` if automatic is on, then `time.zone.set id="Pacific Standard Time"` (Windows ids: "GMT Standard Time" is UK time, "W. Europe Standard Time" Berlin/Paris, "Eastern Standard Time" New York, "India Standard Time", "AUS Eastern Standard Time" Sydney, "UTC") |
| Zone should follow travel | `time.auto-zone.enable`. Needs location access on (`time.locationAccess`). A VPN can make it guess wrong |
| Clock minutes off (sign-ins, certificates, two-factor codes fail) | `time.sync.now` (Confirm, admin). Needs "Set time automatically" on (`time.automaticTime`); turning that on is the user's step in Settings > Time & language > Date & time |
| Clock wrong after every restart or power cut | A flat CMOS battery on a desktop (CR2032 coin cell). Dual-booting Linux sets the hardware clock to UTC: fix that on the Linux side (`timedatectl set-local-rtc 1`) or not at all, rather than with a Windows registry tweak |

## Keyboards

- Keyboard ids are `language:layout`, such as `0409:00020409` (United States-International). `get_everyday_settings` shows installed ones; `find_layout` searches by name.
- `keyboard.layout.add language=en-US layout=0409:00020409` adds a keyboard. Without `layout`, the language's own keyboard. A new language goes to the end of the list, so the display language doesn't change.
- `keyboard.layout.remove layout=0409:00000409` (add `language=` if the same keyboard is under two languages). The first language keeps at least one keyboard, and the last keyboard is never removed.
- **Characters suddenly wrong** (@ and " swapped, # where \\ should be, Y and Z swapped): another keyboard got selected with Win+Space or Left Alt+Shift. Switch back with Win+Space, then remove the keyboard that isn't needed.
- **A removed keyboard keeps coming back:** Windows sometimes keeps a layout it doesn't list. Add that layout with `keyboard.layout.add`, then remove it with `keyboard.layout.remove`; that rewrites the list cleanly. If it comes back again after a restart, it's a sign-in screen or other-account copy: Settings > Time & language > Language & region > Administrative language settings > Copy settings.
- The Alt+Shift shortcut itself is changed in Settings > Time & language > Typing > Advanced keyboard settings > Input language hot keys.

## Print Screen

- Windows 11 opens the Snipping Tool on Print Screen by default (`keyboard.printScreenOpensSnipping`).
- `keyboard.print-screen.snipping.disable` makes it copy the whole screen to the clipboard again, which screenshot apps (ShareX, Greenshot, Lightshot) need to use the key. `.enable` turns it back on. Both take effect after signing out and in.
- Win+Shift+S always opens the Snipping Tool; Win+Print Screen saves a screenshot to Pictures\Screenshots.
