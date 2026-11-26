# Broken-PC scenarios

The round trips prove undo works. The scenarios prove the diagnosis works: each one plants a real fault in a throwaway Windows, then checks that the read-only tool a person's question leads to names the cause, and the action that fixes it.

## Level 1: no model

`tests/scenarios/scenarios.yaml` lists the scenarios. Each has:

| Field | What it is |
| --- | --- |
| `question` | What the person would ask, in their words (for level 2) |
| `plant` | PowerShell that creates the fault, run as an administrator |
| `cleanup` | PowerShell that removes it, so the next scenario starts clean |
| `check` | The `jumpbag` command whose JSON should explain it (the same data the MCP tool returns) |
| `expect.finding` | A regular expression one finding must match |
| `expect.action` | The action id (or id prefix) that finding, or one of the network diagnosis's fixes, must name; left out when no action applies and the explanation is the answer |

`jumpbag scenario run <file> [--only <id>] [--out <file>]` runs them. It changes Windows for real, so it refuses to run anywhere but a disposable virtual machine, with the same check as the round trips. In Windows Sandbox:

```powershell
./tests/sandbox/Invoke-RoundTrips.ps1 -Scenarios -DisableAppControlInSandbox
```

A scenario passes only when a finding matches and names the fix. "Found the cause but no fix" counts as a failure: a finding that explains the problem but leaves the model to improvise the fix is the gap this suite exists to find.

A unit test keeps the file honest: every scenario has a plant, a cleanup and a valid pattern, and every expected action exists in the packs.

## Results

2026-11-26, Windows Sandbox: **20 of 20 pass** (19 before protected services could be turned back on).

The first run passed 14 of 20. Of the 6 failures:

- Two findings named the cause but no fix: a `.wslconfig` typo and a disabled print spooler. They now name `wsl.config.set` and `services.start-type.set`.
- Three were the scenarios' own mistakes: the machine-wide proxy finding says "machine-wide proxy", not "WinHTTP", which the expectation required; a user proxy was planted only in the mirror values Windows doesn't use; and a Bluetooth fault can't exist in a Sandbox with no Bluetooth adapter. That one was replaced by a disabled Windows Audio service, which turned up a real gap: it produced only a vague note, and is now a finding with its fix, ahead of anything about devices.
- One needed a policy decision (below).

The last one, **update-service-disabled**, needed a policy change: the finding named the disabled Windows Update service, but `services.start-type.set` refused every protected service, even turning one back on. Protected services may now be turned back on, never off ([SAFETY.md](SAFETY.md#protected-services)), and the finding names the fix with Windows' own start type.

## Through the checkup

`--checkup` (`Invoke-RoundTrips.ps1 -Scenarios -Checkup`) checks each fault against `jumpbag checkup` instead of the area's own tool, and ranks the expected finding among the findings the clean machine didn't already have (a baseline checkup runs first).

2026-11-26, Windows Sandbox: **20 of 20 found, with their fix.** Ranked among the new findings, the expected one came first in 15 of 18, and in the top 3 in all 18; the other 2 (a WSUS policy and UAC off) were already true of the clean Sandbox. In the 3 where it came second (dead PATH entries, a shadowed tool, a `.wslconfig` typo), another new finding ranked above it; which one wasn't recorded. The first checkup run missed 4: the two sound scenarios found nothing, probably because the sound check ran out of time with 23 checks running at once (they passed once its limit went from 6 to 12 seconds); one scenario's pattern was too literal; and the runner matched against escaped JSON.

## Level 2: with a model (not built yet)

Run an agent headless against each `question`, with the fault planted, and check which tools it calls and what it proposes. Occasional, not in CI.

## Adding a scenario

Pick a fault people actually hit (see [demand](demand.md)) that can be planted and removed without a restart. Write the expectation from what a good answer must contain, not from what the tool happens to say today; if it fails, that's the finding.
