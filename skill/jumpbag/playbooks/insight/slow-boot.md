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
   - Unexpected shutdowns (`get_crash_history`): they can cause slow boots, with disk checks and recovery.
5. Recommend specific items to disable, with `startup.user-item.disable` or `startup.machine-item.disable` (undoable), or Task Manager's "Startup apps" tab for Store apps. Expect the biggest gain from launchers, Docker Desktop and chat apps.
6. **When the boot findings don't explain the delay** (boots are slow but `slowItems` is empty or small, or the time goes to a phase no item explains), a boot trace can. Recording one is the user's step: Windows Performance Recorder (the WPR app, with "Boot" as the performance scenario) records across a restart and writes an .etl file of a few hundred MB. Explain that, and let them decide. If Microsoft's ETW MCP is connected (check that its tools are available; don't assume it is), it can analyse the trace; otherwise Windows Performance Analyzer opens it. JumpBag doesn't parse traces itself.
