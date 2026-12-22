# Recipes

A recipe is the setup of a PC in a file. It holds the settings JumpBag changed, and the commands and scripts that did the rest. You export one from a PC you like and keep it in git. Then you can apply it to a new PC, or check a PC against it later.

```powershell
jumpbag recipe export D:\recipes\dev-box             # write the journal's settings as recipe.yaml
jumpbag recipe show https://github.com/you/dev-box   # fetch it, and print every step and command it runs
jumpbag recipe drift https://github.com/you/dev-box  # what on this PC no longer matches (runs the recipe's checks)
jumpbag recipe apply https://github.com/you/dev-box  # what apply would run and skip (runs the checks; changes nothing else)
jumpbag recipe apply https://github.com/you/dev-box --yes
```

You can give a recipe as a folder with a `recipe.yaml` in it, as the file itself, or as a git URL.

Nobody signs recipes, so read one before you use it. `show` prints every command and runs nothing. Read it before `drift` too. `drift` and `apply` run the recipe's checks, and a check is code from the recipe like any step.

## The file

```yaml
format: 1
title: dev box
description: Explorer the way I like it, Git, and my PowerShell profile.
steps:
  - action: explorer.file-extensions.show
  - action: dev.path.add
    params:
      entry: 'C:\tools\bin'
  - exec: [winget, install, --id, Git.Git, -e, --silent]
    check: [where.exe, git]
  - ps: |
      Copy-Item (Join-Path $Recipe 'files\profile.ps1') $PROFILE -Force
    check_ps: Test-Path $PROFILE
```

Each step is one of these:

| Step | What it runs | It's in place when |
| --- | --- | --- |
| `action`, with `params` | A JumpBag action, as `jumpbag run` does: recorded, checked and undoable | Its `state` checks pass, or its `verify` checks if it has no `state`. This only reads |
| `exec` | A program and its arguments, as `jumpbag exec` does: recorded, with hazards named | Its `check` (a program and arguments) exits 0 |
| `ps` | A PowerShell script | Its `check_ps` (a script) outputs true last |

Without a check, an `exec` or `ps` step runs every time you apply the recipe. So give a check to anything that should run once.

Some actions have no setting to check. A one-off action is a driver rollback or a cache reset, for example. A temporary action is a pause of updates or of Defender. `apply` runs these every time, and `export` leaves them out.

Commands, scripts and checks run in the recipe's folder. To use a file you keep there, write `{recipe}` in `exec` and `check`: `[powershell.exe, -File, '{recipe}\scripts\setup.ps1']`. In a script, use `$Recipe`.

## Export

`jumpbag recipe export <folder> [--since <checkpoint | journal entry>] [--title T] [--execs] [--force]` reads the journal and writes `recipe.yaml`.

**Actions.** Every action you didn't undo becomes a step. Export checks each one on this PC now. A setting that isn't in place, for example after a rollback, is written as a comment with a note. Uncomment it to include it. Export leaves out changes you undid, runs that failed or were refused, and one-off and temporary actions. It tells you what it left out and why.

**Repeats.** If you changed the same setting more than once, export keeps only the last value. If you ran exactly the same thing twice, it writes it once. The action's `setting_key` says which runs change the same setting. Two registry values with different names are two settings. An earlier value that a later run changed again, and that isn't in place now, is left out.

**Commands.** Export can't tell a command that changed something from one that only looked. So it writes commands from `jumpbag exec` as comments, with the time they ran. Remove the `#` from the ones you want, and add a check. `--execs` writes them all as steps. Export leaves out commands that failed, and JumpBag's own commands.

**Scripts.** `exec --ps` becomes a `ps` step. If you ran a script with `powershell -File`, export copies it into the recipe's `scripts` folder. A step that another recipe ran gets `{recipe}` in place of that recipe's folder, and a note that says where its files are.

**Where to start.** `--since` starts from a checkpoint or a journal entry, such as the checkpoint from a new install.

Read the recipe before you share it, because it holds the paths and values you set. Then put it in a git repository and push it.

## Show, drift and apply

**show** prints the whole recipe: the plan of each action, each command, script and check, every hazard, and every other file in the folder. It prints scripts in full, and runs nothing from the recipe. For a git URL, it clones the recipe into `%LOCALAPPDATA%\JumpBag\recipes` (or `JUMPBAG_RECIPES`), or pulls the newest commit. It names the commit it read.

**drift** checks each step and says whether it's in place, has drifted, can't be told, or can't run here.

- "Can't be told" means a command without a check, or a one-off action. It also covers machine settings that need administrator rights to read.
- "Can't run here" means that this JumpBag doesn't have the action.
- Drift changes nothing itself, but it runs the recipe's checks. Those should only look. If a check has a hazard, drift doesn't run it and reports that step as can't tell.
- It exits 1 when something drifted. Use `--json` in scripts.

**apply** without `--yes` lists what it would run and skip, with hazards. With `--yes`, it:

1. Takes a checkpoint, `before recipe <title>`. `--no-checkpoint` skips this.
2. Runs each step that isn't in place, in order, and skips the rest.
3. Stops at the first failure. `--keep-going` makes it continue.
4. Reports each step as applied, in place, skipped, failed or not run.

A skipped step is one that the action itself refused, without changing anything. Maybe this PC doesn't have the device, or Secure Boot is on for test signing. Such a step isn't in place, so `apply` exits 1 and tells you. Fix the cause and apply again, or remove the step from the recipe.

JumpBag tries one boot change for each restart. If a recipe has two, the second is skipped the first time. Restart, and apply it again.

You can apply a recipe twice. The second run skips what's in place.

**To undo a recipe**, use `jumpbag undo --since <entry>` for its actions, or `jumpbag rollback <checkpoint>` for everything the checkpoint covers, including what commands changed. Anything outside that stays, such as an installed program.

**Admin rights.** A step that needs them needs a session (`jumpbag session start`) or an elevated terminal. If a session is open, `drift` and `apply` use it. `show` and `export` always run as you. For a git recipe, `drift` and `apply` ask git which commit they read, with the session's rights. JumpBag never looks for git, or any other program it starts, in the current folder. When they run elevated, `drift` and `apply` refuse a recipe folder that another account could change, before they run any check.

**Git.** Only `show` downloads. `drift` and `apply` use the commit that `show` fetched, so what runs is what you read. They refuse a URL that `show` never fetched. To get an update, run `show` again and read it. Private repositories work with the credentials git already has (a credential manager or an SSH key). Git never asks for them.

## For pack authors

Three optional fields in an action's manifest tell recipes how to treat it. [Writing an action pack](pack-authoring.md) covers the rest.

**`recipe: setting | one-off | temporary`**

- A setting is exported, and drift checks it.
- A one-off is a cleanup, a repair or a rollback. A temporary change is a pause with a timer, or ownership taken for one tweak. Neither is exported, and `apply` runs them every time.
- The default is `one-off` for an irreversible action, and `setting` for any other.

**`setting_key:`** names the parameters that say which setting a run changes.

- Use `[path, name]` for a registry value, `[adapter]` for DNS servers, and `[]` for an action with one setting, such as the time zone.
- Runs with the same values for these change the same setting, so export keeps only the last one.
- Without it, every parameter counts, and runs with different parameters are different settings. That's right for two folders on PATH, or two Defender exclusions.
- An action that replaces a value needs it. Otherwise export takes each value for a setting of its own, and writes the old value as a comment, because it isn't in place. The validator warns about a `.set` action that has parameters but no `setting_key`.
- It's for settings only.

**`state:`** holds checks that say whether the setting is in place. They have the same form as `verify`.

- Use it when `verify` doesn't answer that. A boot change passes `verify` when it's ready for its trial restart, but it's in place only when the boot entry has the value.
- Without it, drift reads `verify`.
- If an action needs administrator rights and its checks don't pass without them, drift reports "can't tell". The checks may only have failed to read.
