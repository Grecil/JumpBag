# Slow boot

Goal: say how long boot takes, what slows it, and what to turn off.

1. Call `get_boot_performance` and `get_startup_items`. If services look relevant, also call `get_services`.
2. **With administrator rights**, `recentBoots` and `slowItems` are filled in:
   - Report the median boot time (`medianBootSeconds`). As a rough guide on an SSD: under 30 s is good, 30 to 60 s is average, over 60 s is slow.
   - `mainPathSeconds` is time to the desktop; `postBootSeconds` is the sluggish period after it, which startup apps cause.
   - `slowItems` names the apps, drivers and services that made boots slower, with their total delay. Lead with the worst ones.
3. **Without administrator rights**, timing isn't available. Say so once, then work from startup items:
   - Count the enabled startup items and scheduled tasks. Store apps' startup tasks (`location: "Store app startup task"`) count too: turn those off in Settings, Apps, Startup, or Task Manager's Startup tab (the startup pack's actions cover Run keys and Startup folders, not these).
   - Flag the usual heavy ones: game launchers (Steam, Epic, EA, Battle.net), chat apps (Discord, Teams, Slack), cloud sync, updaters, vendor utilities, and Docker Desktop.
   - Leave alone: security (`SecurityHealth`), audio, touchpad and pen drivers, and anything the user relies on at login.
4. Check the context:
   - `fastStartupEnabled`: when it's on, "Shut down" doesn't fully restart Windows. Restart is a real restart. When the notes say Fast Startup is on but inactive, hibernation is off.
   - Uptime over a few days: a restart often helps on its own.
   - Unexpected shutdowns: they can cause slow boots, with disk checks and recovery.
5. Recommend specific items to disable. In phase 1 the user does it: Task Manager, then the "Startup apps" tab, select the app, then Disable. Disabling is fully reversible there. Expect the biggest gain from launchers, Docker Desktop and chat apps.
