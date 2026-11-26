# Broken-PC scenarios

The round trips prove undo works. The scenarios prove the diagnosis works: each one plants a real fault in a throwaway Windows, then checks that the read-only tool a person's question leads to names the cause, and the action that fixes it.

## The scenario file

`tests/scenarios/scenarios.yaml` lists the scenarios. Each has:

| Field | What it is |
| --- | --- |
| `question` | What the person would ask, in their words |
| `plant` | PowerShell that creates the fault, run as an administrator |
| `cleanup` | PowerShell that removes it, so the next scenario starts clean |
| `check` | The `jumpbag` command whose JSON should explain it (the same data the MCP tool returns) |
| `expect.finding` | A regular expression one finding must match |
| `expect.action` | The action id (or id prefix) that finding, or one of the network diagnosis's fixes, must name; left out when no action applies and the explanation is the answer |

## Running them

`jumpbag scenario run <file> [--only <id>] [--out <file>]` runs them. It changes Windows for real, so it refuses to run anywhere but a disposable virtual machine, with the same check as the round trips. In Windows Sandbox:

```powershell
./tests/sandbox/Invoke-RoundTrips.ps1 -Scenarios -DisableAppControlInSandbox
```

A scenario passes only when a finding matches and names the fix. "Found the cause but no fix" counts as a failure: a finding that explains the problem but leaves the model to improvise the fix is the gap this suite exists to find.

A unit test keeps the file honest: every scenario has a plant, a cleanup and a valid pattern, and every expected action exists in the packs.

## Through the checkup

`--checkup` (`Invoke-RoundTrips.ps1 -Scenarios -Checkup`) checks each fault against `jumpbag checkup` instead of the area's own tool, and ranks the expected finding among the findings the clean machine didn't already have (a baseline checkup runs first).

## Adding a scenario

Pick a fault people actually hit that can be planted and removed without a restart. Write the expectation from what a good answer must contain, not from what the tool happens to say today; if it fails, that's the finding.
