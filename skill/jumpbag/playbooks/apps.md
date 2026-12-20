<!-- Use for: Find, install, update and remove apps with winget, the Windows package manager - exact package IDs, the winget and Microsoft Store sources, upgrading safely, pinning versions, and exporting an app list to set up a new PC. Use when the user wants to install or update software, check for outdated apps, move apps to a new PC, or asks about winget. -->

# Apps: winget

## Rules

- **Reading is free:** `winget search`, `show`, `list`, `upgrade` (without `--all` or an ID, it only lists).
- **Installing, upgrading and uninstalling are Confirm tier.** Show what will happen (the exact package ID, version and publisher), get a yes, then run it. There's no apps pack, so no undo: say that undoing an install means uninstalling, and undoing an upgrade means reinstalling the old version. A checkpoint taken first makes `jumpbag diff` list what the installer added (programs, services, startup entries, scheduled tasks); rollback puts back the settings it changed, but doesn't uninstall the program.
- **Always use exact IDs:** `--id <Id> --exact`. Names are ambiguous; a search for "zoom" returns several packages.
- **Accepting terms is the user's decision.** `--accept-package-agreements` and `--accept-source-agreements` accept licenses on their behalf; only add them after the user approved the install, and say so.
- Only official sources: `winget` (the community repository, with publisher-verified manifests) and `msstore`. Don't add third-party sources.

## Common tasks

| Task | Command |
| --- | --- |
| Find a package | `winget search "<name>"`, then `winget show --id <Id> --exact` to check the publisher and homepage |
| Install | `winget install --id <Id> --exact --source winget` |
| What's installed | `winget list` (also shows apps winget didn't install) |
| What's outdated | `winget upgrade` |
| Update one app | `winget upgrade --id <Id> --exact` |
| Update everything | `winget upgrade --all`, only after showing the list and getting a yes. Prefer per-app upgrades for drivers, GPU software and dev runtimes |
| Remove | `winget uninstall --id <Id> --exact` |
| Keep a version | `winget pin add --id <Id> --exact` (for example a GPU driver or a Python version); `winget pin list`, `pin remove` |
| Install a specific version | `winget install --id <Id> --exact --version <v>`; versions are listed by `winget show --id <Id> --versions` |

## New PC: export and import

1. On the old PC: `winget export -o "$env:USERPROFILE\Desktop\apps.json"` (read-only; apps winget can't match are reported and skipped).
2. Review the list with the user and remove what they don't want.
3. On the new PC: `winget import -i apps.json` (Confirm tier: it installs everything listed).

To keep installs with the rest of a PC's setup, put them in a recipe (see the [recipes](recipes.md) playbook): a step `exec: [winget, install, --id, <Id>, --exact]` with `check: [winget, list, --id, <Id>, --exact]`, which succeeds only when it's installed, so apply skips it then.

## Microsoft Store apps

Store apps have IDs like `9N26S50LN705`. Install them with `--source msstore`. The Store's terms must be accepted once.

## Troubleshooting

| Problem | Fix |
| --- | --- |
| `winget` not found | It comes with "App Installer" from the Microsoft Store; update that |
| "No package found" | Search by publisher or a shorter name; check `winget source list` and `winget source update` |
| Installer hash mismatch | The vendor changed the file; wait for the manifest update, or use the vendor's site. Don't use `--ignore-security-hash` |
| An upgrade keeps showing | The app updates itself differently, or winget can't detect the version; `winget pin add` to hide it, or upgrade in the app |
| Needs admin | Some installers are machine-wide; run from an elevated terminal, or use `--scope user` when the package supports it |
