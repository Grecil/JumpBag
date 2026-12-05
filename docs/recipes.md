# Recipes

A recipe is the setup of a PC written down: the settings JumpBag changed, and the commands and scripts that installed or configured the rest. Export one from a PC you've set up, keep it in a git repository, and apply it to a fresh install, or check a PC against it later.

```powershell
jumpbag recipe export D:\recipes\dev-box             # write the journal's settings as recipe.yaml
jumpbag recipe show https://github.com/you/dev-box   # fetch it, and print every step and command it runs
jumpbag recipe drift https://github.com/you/dev-box  # what on this PC no longer matches (runs the recipe's checks)
jumpbag recipe apply https://github.com/you/dev-box  # what apply would run and skip (runs the checks; changes nothing else)
jumpbag recipe apply https://github.com/you/dev-box --yes
```

A recipe is a folder holding `recipe.yaml`, the file itself, or a git URL. There's no signing: `show` prints every command before anything runs, and that's the gate. Read it before `drift` too: drift and apply run the recipe's checks to tell what's in place, and a check is the recipe's code like any step.

## The file

```yaml
format: 1
title: dev box
description: Explorer the way I like it, Git, and my PowerShell profile.
steps:
  - action: explorer.file-extensions.show
  - action: dev.path.add
    params:
      path: 'C:\tools\bin'
  - exec: [winget, install, --id, Git.Git, -e, --silent]
    check: [where.exe, git]
  - ps: |
      Copy-Item (Join-Path $Recipe 'files\profile.ps1') $PROFILE -Force
    check_ps: Test-Path $PROFILE
```

Each step is exactly one of:

| Step | What it runs | In place when |
| --- | --- | --- |
| `action` (with `params`) | A JumpBag action, as `jumpbag run` does: journaled, verified, undoable | Its `state` checks pass (or its `verify` checks, for an action without `state`), read without changing anything |
| `exec` | A program and its arguments, as `jumpbag exec` runs them: journaled, hazards named | Its `check` (a program and arguments) exits 0 |
| `ps` | A PowerShell script | Its `check_ps` (a script) outputs true last |

An `exec` or `ps` step without a check runs every time the recipe is applied, so give one to anything that should run once. A one-off action (a driver rollback, a cache reset) and a temporary one (pausing updates, pausing Defender) have no setting to check: apply runs them every time, and export leaves them out.

In `exec` and `check`, `{recipe}` is the recipe's folder, so files kept next to `recipe.yaml` can be used: `[powershell.exe, -File, '{recipe}\scripts\setup.ps1']`. Scripts see it as `$Recipe`. Commands, scripts and checks run in the recipe's folder.

## Export

`jumpbag recipe export <folder> [--since <checkpoint | journal entry>] [--title T] [--execs] [--force]` reads the journal and writes `recipe.yaml`:

- Every action still in effect is a step. Changes undone since, failed or refused runs, and one-off and temporary actions are left out, and the output lists each with why.
- When the same action changed the same setting more than once, an earlier value a later run replaced (it isn't in place now) is dropped, and a run repeated exactly is written once. The action's `setting_key` says which runs changed the same setting: two registry values with different names are two settings, so one that has changed back since stays in the recipe, where drift reports it.
- Commands `jumpbag exec` ran are written commented out, with when they ran: export can't tell a command that changed something from one that only looked. Take out the `#`s of the ones that belong, and add a check. `--execs` writes them all as steps. Commands that failed and JumpBag's own commands are left out. `exec --ps` comes back as a `ps` step, and a script run with `powershell -File` is copied into the recipe's `scripts` folder. A step another recipe ran comes back with that recipe's folder written as `{recipe}`, and a note saying where its files are.
- `--since` starts from a checkpoint or a journal entry, such as the checkpoint taken on a fresh install.

Read it over before sharing it: it holds whatever paths and values you set. Then share it as a git repository (`git init`, commit, push).

## Show, drift and apply

**show** prints the recipe: each action's plan as `jumpbag plan` shows it, each command and script in full, each check, every hazard (a check's too), and every other file in the folder (scripts printed in full). It runs nothing from the recipe. For a git URL, `show` clones it into `%LOCALAPPDATA%\JumpBag\recipes` (or `JUMPBAG_RECIPES`), or pulls the newest commit, and names the commit it read.

**drift** checks each step and says which are in place, drifted, can't be told (a command without a check, a one-off action) or can't run here (an action this JumpBag doesn't have). It changes nothing itself, but it runs the recipe's checks, which are meant to only look. A check with a hazard (one that would change boot configuration, say) isn't run: that step is reported as can't tell. It exits 1 when something drifted. `--json` for scripts. Some machine settings can only be read with administrator rights: unelevated, those are reported as can't tell.

**apply** without `--yes` lists what it would run and skip, with hazards. With `--yes` it:

1. takes a checkpoint, `before recipe <title>` (`--no-checkpoint` to skip),
2. runs each step that isn't in place, in order, and skips each that is,
3. stops at the first failure (`--keep-going` to carry on), and reports each step: applied, in place, skipped, failed or not run.

A skipped step is one its action's own check refused, changing nothing: a device this PC doesn't have, Secure Boot on for test signing, Tamper Protection on for pausing Defender. It isn't in place, so apply exits 1 and says so; fix the cause and apply again, or take the step out if this PC shouldn't have it. Boot changes are tried one per restart, so a recipe with two of them needs a restart and a second apply: the second boot step is skipped the first time.

Then `jumpbag undo --since <entry>` undoes the actions it ran, and `jumpbag rollback <checkpoint>` puts back everything the checkpoint saves, commands' changes included. A command's own effects outside the checkpoint's areas (an installed program, say) stay.

Applying a recipe twice is safe: the second run skips what's in place. A step that needs administrator rights needs a session (`jumpbag session start`) or an elevated terminal. With a session open, `drift` and `apply` go through it; `show` and `export` always run as you, so git never runs with administrator rights. Elevated, drift and apply (with or without `--yes`) refuse a recipe folder another account could change before running any check, as `jumpbag run` refuses packs.

**Git and what runs.** Only `show` fetches. `drift` and `apply` read the commit `show` fetched, so what runs is what was read; they refuse a URL `show` never fetched. To take an update, run `show` again and read it. Private repositories work with credentials git already has (a credential manager or an SSH key); git never prompts.

## Pack authors: `recipe`, `setting_key` and `state`

Three optional fields in an action's manifest decide how recipes treat it:

- `recipe: setting | one-off | temporary`. A setting is kept by recipes and checked by drift. A one-off (cleanup, repair, rollback) and a temporary change (a pause with a timer, ownership taken for one tweak) aren't exported, and apply runs them every time. The default is `one-off` for an irreversible action and `setting` otherwise.
- `setting_key:` the parameters that name which setting a run changes: `[path, name]` for a registry value, `[adapter]` for DNS servers, `[]` for an action with one setting such as the time zone. Runs that agree on them change the same setting, so export drops an earlier value a later run replaced. Without it, every parameter counts, and runs with different parameters are different settings (two folders added to PATH, two Defender exclusions). Settings only. An action that replaces a value needs it, or a replaced value stays in the recipe and drift reports it as changed back; the validator warns about a `.set` action with parameters that doesn't declare one.
- `state:` checks, in the same form as `verify`, for when the setting is in place and `verify` doesn't say it: a boot change is verified as armed for its trial restart, but it's in place when the boot entry has the value. Without `state`, drift reads `verify`. When an action that needs administrator rights doesn't pass its checks unelevated, drift reports it as can't tell rather than drifted, since the checks may only have failed to read.

See [pack-authoring.md](pack-authoring.md).
