---
name: windows-ricing
description: Customize how Windows looks ("ricing") with one coherent theme and one undo - dark or light mode, accent colour on Start, the taskbar and title bars, transparency, wallpaper (picture or solid colour), Windows Terminal colour schemes and fonts, designing a theme from a description ("a cozy dark desktop with warm colours", "like a Nord setup"), and what ricing tools such as Rainmeter, Windhawk, GlazeWM, komorebi, Zebar, YASB and Flow Launcher do and cost in RAM and CPU. Use when the user wants to change the look of Windows, theme their desktop or terminal, asks about a ricing tool, or wants their old look back.
---

# Ricing

## Rules

- **Look first:** `get_appearance` (read-only): mode, accent, wallpaper, Terminal's scheme and font, the themes ready to apply (each checked, with problems listed), and the ricing tools with install state and running cost.
- **Every change is a theme**, applied with `theme.apply theme="<name>"` as one transaction. One `agent undo <entry>` brings the whole previous look back, Terminal's settings file byte for byte. Don't edit the registry or Terminal's settings by hand for looks.
- **Keep it coherent:** one palette and one font across every part. Before installing more tools, say what each costs (`tools[].memoryMb`, `cpuPercent` while running) and that Windows' own settings plus a theme are free.
- Installing ricing tools is the user's choice: give the winget id from `get_appearance` (windows-apps skill). Windhawk mods and shell replacements (StartAllBack, ExplorerPatcher) hook into Explorer; explain that before suggesting them.

## Themes

Built-in: **fjord** (cool dark blues), **ember** (warm dark browns, orange accent on the taskbar), **paper** (light). The user's own themes live in `%LOCALAPPDATA%\Agent\themes\<name>.json` and win over built-ins of the same name.

### Designing one from a description

1. Pick a palette: background, surface (a step lighter in dark themes), foreground, muted, accent, and 16 terminal colours (black, red, green, yellow, blue, purple, cyan, white, then bright versions). Keep text contrast at least 4.5:1 against the background; the accent should stand out from both.
2. Write the file (only `name` and `palette.accent` are required; parts left out aren't touched):

```json
{
  "name": "Dusk",
  "description": "Purple-grey dark with a rose accent.",
  "mode": "dark",
  "palette": {
    "background": "#1E1B26", "surface": "#2A2635", "foreground": "#E6E1EE", "muted": "#6A6380", "accent": "#E58FAE",
    "ansi": ["#2A2635", "#E06C82", "#9BCB8F", "#E8C68A", "#8FA6E6", "#C49AE6", "#86C9D4", "#E6E1EE",
             "#6A6380", "#EC8398", "#B0DBA5", "#F1D5A0", "#A6B9EE", "#D3B0EE", "#9ED6DF", "#F7F4FA"]
  },
  "font": { "family": "Cascadia Mono", "size": 11 },
  "transparency": true,
  "accentOnTaskbar": false,
  "accentOnTitleBars": true,
  "wallpaper": { "color": "#1E1B26" },
  "terminal": true
}
```

3. `get_appearance` shows whether it's valid (unknown fields are errors, so typos don't pass silently). Then `theme.apply theme="Dusk"`.
4. Tell the user how to go back: `agent undo <entry>` from the run.

| Field | Notes |
| --- | --- |
| `mode` | dark or light, for apps and Windows together |
| `accentOnTaskbar` | Start and taskbar in the accent colour; Windows only allows it in dark mode |
| `wallpaper` | `{ "color": "#..." }`, or `{ "image": "C:\\full\\path.jpg", "fit": "fill" }` (fill, fit, stretch, center, tile, span). Refused while the background is a slideshow or Spotlight, which undo couldn't bring back |
| `font` | Used for Windows Terminal now. Must be installed; Cascadia Code and Cascadia Mono come with Terminal. Nerd Fonts (icons for prompts) are installed per font, e.g. from nerdfonts.com or `winget search nerd` |
| `spacing` | `{ "gap": 8, "corners": "rounded", "border": 3 }`: pixels between tiled windows and at the screen edges (GlazeWM leaves its top gap alone, since it usually makes room for a bar), corners square, rounded or small_rounded (GlazeWM, Windows 11), border thickness (komorebi) |
| `tiling` | Colours window borders (focused = accent, others = muted) and applies `spacing` in GlazeWM's `.glzr\glazewm\config.yaml` and/or `komorebi.json`, whichever exist. Needs one of them installed and run once. A komorebi.json with a named `"theme"` is refused, since that overrides border colours |
| `bar` | Adds a marked block at the end of YASB's `styles.css`: bar background, text, widget backgrounds, the accent for active items, menus and tooltips, and the font (must be installed system-wide). YASB reloads it on its own |
| `terminal` | Adds the scheme "Agent - <name>" and makes it and the font the default for every profile. Needs `ansi`, `background` and `foreground`. Comments in Terminal's settings aren't kept while the theme is on; undo restores the file exactly |

## Ricing tools

| Tool | What | Notes |
| --- | --- | --- |
| Rainmeter | Desktop widgets | Skins are .ini files; light when skins update once a second or slower |
| Windhawk | Mods for the taskbar, Start, Explorer | Each mod injects into Explorer; a broken mod can crash it. Add one at a time |
| GlazeWM, komorebi | Tiling window managers | Config files; komorebi pairs with its own bar or YASB |
| Zebar, YASB | Status bars | Web-based (Zebar) or Python (YASB); check memory in `get_appearance` |
| Flow Launcher, PowerToys Run | Launchers | |
| TranslucentTB | Transparent taskbar | Small |
| Lively Wallpaper | Animated wallpapers | Video and web wallpapers cost GPU and battery; pause on battery |

### Bar and tiling

- Built-in themes don't set `tiling` or `bar` (they'd be refused where the tools aren't installed). To theme them, copy a built-in into the user's themes folder under a new name and add `"spacing"`, `"tiling": true` and/or `"bar": true`.
- Only colours, gaps, borders, corners and the bar font change. Keybindings, workspaces, rules and widgets are the user's. A config of an unexpected shape (another version) is refused rather than guessed at.
- **After applying:** a running GlazeWM is reloaded by the action, and YASB reloads by itself. komorebi: restart it (`komorebic stop`, then `komorebic start`) so it reads komorebi.json again.
- Fresh installs: GlazeWM writes its config the first time it starts (and starts Zebar, which comes with it; GlazeWM's config can drop that startup command). YASB 2.x writes its config only after its "Welcome to YASB" window is completed by the user. Starting GlazeWM tiles every open window at once, so say that first.
- Zebar isn't themed yet: its widgets are HTML and its data API isn't confirmed for this version.

Coming next in phase 8: Rainmeter skins written from a description, with a screenshot check.
