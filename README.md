# JumpBag

JumpBag helps an AI agent find out what's wrong with a Windows PC, and fix it. It works with Claude Code, the Claude app, Cursor, VS Code and Codex.

Windows keeps records of crashes, slow boots, failed updates and dropped connections, but they're hard to read. JumpBag gives your agent 39 tools that read them and look for the cause.

It also has 117 actions that change things, from turning off a startup app to rolling back a driver. Most of them can be undone. They save the current state before they change anything, and check the result afterwards. If the change didn't work, JumpBag puts the old state back. If you change your mind later, `jumpbag undo` does the same.

Some changes don't come from JumpBag: a script you found online, an installer, a command the agent wrote itself. Take a checkpoint before you run one. Then `jumpbag diff` shows what it changed, and `jumpbag rollback` puts the settings back.

## Install

1. Download the zip from [Releases](https://github.com/Grecil/JumpBag/releases). Most PCs need `win-x64`.
2. Unzip it, open a terminal in that folder, and run:

   ```powershell
   .\jumpbag.exe setup
   ```

3. Restart your AI client and ask it something, like "why is my PC slow?" or "what changed since last week?"

Setup finds your AI clients and connects JumpBag to each one. It also adds the `jumpbag` command to your PATH. To update, run `setup` from a newer zip. To uninstall, run `jumpbag setup --remove`.

A few things to know:

- JumpBag isn't code-signed yet, so SmartScreen may show a warning. Smart App Control blocks unsigned programs, so JumpBag runs only when it's off. You'll find it in Windows Security, under App & browser control. Some versions of Windows can't turn it on again without a reinstall.
- If you use the Claude app, run setup from a normal terminal, not the one inside the app. Then work in the Code tab. The regular chat can use the tools, but not the actions.
- There's also a `win-arm64` zip. It hasn't been tested on an ARM PC yet.

## Admin rights

Most of the tools work without admin rights. When the agent needs them, it opens a session. You get one UAC prompt, and the session lasts two hours. JumpBag takes a checkpoint when the session starts, and logs every command. To end it early, run `jumpbag session end`.

Your AI client asks you before it runs a command. Keep that on for `jumpbag run`, `jumpbag exec` and `jumpbag rollback`, because that's where you approve changes. Before a bigger change, such as a boot setting, the agent tells you what could go wrong and how to go back. Then it waits for your yes.

## Privacy

JumpBag has no telemetry. But what its tools read becomes part of your conversation, so your AI provider sees it too. That can include user names, Wi-Fi names, and secrets stored in the registry or in environment variables. Nothing is masked.

## What it covers

| Area | It can find | It can |
| --- | --- | --- |
| **Speed** | What uses the CPU, memory, disk and GPU, and what slows down startup | Turn off startup apps, change services and the power plan |
| **Crashes** | Blue screens and the likely driver, disk and battery health | Roll back a driver |
| **Network** | Which part is broken, and how crowded your Wi-Fi is | Fix DNS, proxy and IP settings, turn off a firewall rule that blocks you |
| **Disk space** | What fills a drive, folder by folder | Clear temp files and caches, delete the files you pick |
| **Lost files** | Where a deleted file might still exist | Run Windows File Recovery |
| **Windows Update** | Failed updates, damaged system files, waiting restarts | Repair system files, reset the update cache, pause updates |
| **WSL and virtual machines** | Why WSL won't start, and what clashes with Hyper-V | Edit `.wslconfig`, move a distro, turn the hypervisor on or off |
| **Screens, sound, printers** | Refresh rates, default devices, stuck print jobs | Set the refresh rate, HDR and default devices, clear the print queue |
| **Sharing** | Why a shared folder or Remote Desktop doesn't work | Turn on file sharing or Remote Desktop |
| **Accounts and permissions** | Who owns a file, why access is denied, which policy controls a setting | Add or remove an administrator, take ownership of a folder |
| **Developer setup** | Which copy of a tool runs, PATH repeats, CUDA | Clean up PATH, turn on long paths |
| **Security** | The state of Defender, the firewall, BitLocker and Secure Boot | Add Defender exclusions, clear startup entries that malware uses |
| **Look and feel** | Languages, keyboards, time zone | Change Explorer, the taskbar and privacy settings, remove preinstalled apps |

When no tool fits, the agent can read any event log, registry key or WMI class. The [tool list](docs/insight.md) describes every tool, and `jumpbag actions` lists every action.

## What else it does

- **It works offline.** `jumpbag network fix` finds and fixes common network problems step by step, without an AI model. `jumpbag repair fix` and `jumpbag drivers fix` do the same for Windows repair and drivers.
- **It reverts changes that cut you off.** If a network change breaks the connection, or you don't confirm a new display setting, JumpBag puts the old one back.
- **It tries boot changes once.** A new boot setting goes on a copy of the boot entry. If Windows doesn't start with it, restart and you're back on the old one.
- **It remembers your setup.** `jumpbag recipe export` writes the settings you changed to a file. Keep it in git, and apply it to your next PC. See [recipes](docs/recipes.md).

[How JumpBag keeps changes safe](docs/SAFETY.md) explains undo, checkpoints and their limits.

## Optional extras

- `jumpbag setup --service`, from an admin terminal, adds a watcher that runs in the background. It notices slow boots, crashes and disk errors as they happen.
- `jumpbag setup --tray` adds a tray icon. It shows what the watcher found, and whether an admin session is open.

Both are off unless you ask for them. To remove one, run `jumpbag setup --remove --service` or `jumpbag setup --remove --tray`.

## Build from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
git clone https://github.com/Grecil/JumpBag.git
cd JumpBag
powershell -NoProfile -ExecutionPolicy Bypass -File .\skill\install.ps1
```

This builds a release and runs the same setup. Add `-Service` or `-Tray` for the extras.

## Feedback

Tell us how it went, especially what didn't work. At the end of a session, paste the prompt from [docs/tester-report.md](docs/tester-report.md) into your agent, and it writes a short report. Send the report to grecilunadkat@gmail.com, open a [GitHub issue](https://github.com/Grecil/JumpBag/issues/new?title=Tester%20report%3A%20), or message [@grecil_](https://x.com/grecil_) on X.

## Docs

- **Guides:** [tools](docs/insight.md) · [network](docs/network.md) · [repair and drivers](docs/repair-and-drivers.md) · [WSL](docs/wsl.md) · [developer setup](docs/dev.md) · [sharing, accounts and permissions](docs/sharing.md) · [displays, sound and printers](docs/peripherals.md) · [everyday settings](docs/settings.md) · [checkpoints and rollback](docs/time-machine.md) · [recipes](docs/recipes.md) · [watcher](docs/watcher.md)
- **Reference:** [safety](docs/SAFETY.md) · [writing packs](docs/pack-authoring.md) · [test scenarios](docs/scenarios.md)
- **Project:** [changelog](CHANGELOG.md) · [contributing](CONTRIBUTING.md) · [security](SECURITY.md)

## License

[Apache 2.0](LICENSE). Each release lists the licenses of the libraries it uses in `THIRD-PARTY-NOTICES.txt`.
