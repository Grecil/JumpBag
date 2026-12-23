# Contributing

Thanks for helping. The most useful thing you can add is an action pack. Packs are how JumpBag learns to manage more of Windows.

## Before you start

- Read the [safety rules](docs/SAFETY.md). JumpBag makes changes easy to undo, and it doesn't refuse them. A change that adds masking, refusals or a prompt for each change won't merge. A change that makes undo work better will.
- For a new pack, read the [pack guide](docs/pack-authoring.md) and copy `docs/examples/example`.
- For a change to the core (the engine, the hazards or the MCP server), open an issue with a short design note first.

## What belongs in JumpBag

Build what works on every PC without setup, and leads to a fix.

Leave the rest to tools made for it. If a job needs installs, symbols, recorded traces or an expert to read the result, it doesn't belong here. Microsoft's [WinDbg MCP](https://devblogs.microsoft.com/performance-diagnostics/introducing-windbg-mcp-debug-with-natural-language-grounded-in-evidence/) reads crash dumps, and its ETW MCP (the NuGet package `Microsoft.Windows.EventTracing.MCP`) reads performance traces. Don't add symbol resolution or trace parsing to JumpBag.

These are out of scope too:

- **Diagnosing another PC** over WinRM or PowerShell remoting, for now. JumpBag works on the PC it runs on.
- **An MCP transport other than stdio.** Any program on the PC could reach an HTTP endpoint, and possibly web pages could too.
- **Registry cleaners, and anything that deletes on its own.** JumpBag may point out data that an uninstalled app seems to have left. You decide, one item at a time.
- **Code under a licence that doesn't fit Apache 2.0.** MIT, BSD and Apache are fine.
- **Code without credit**, wherever it came from. When you credit an idea, link only pages you opened yourself.

## Development setup

- Install the [.NET 10 SDK](https://dotnet.microsoft.com/download).
- For pack tests, install PowerShell 7 and Pester 5.5 or later: `Install-Module Pester -MinimumVersion 5.5.0 -Scope CurrentUser`
- Use a Windows VM for pack tests that change the system.
- Windows blocks script files by default. Run the repository's scripts (`skill/install.ps1`, `build/*.ps1`, `tests/sandbox/*.ps1`) as `powershell -NoProfile -ExecutionPolicy Bypass -File <script> ...`. That allows one run and leaves the policy alone.

```powershell
dotnet build JumpBag.slnx
dotnet test JumpBag.slnx
dotnet run --project src/JumpBag.Cli -- pack validate packs
Invoke-Pester -Path packs
```

Other scripts you may need:

- `tests/sandbox/Invoke-RoundTrips.ps1` runs each action and its undo in Windows Sandbox. Add `-Release <zip>` to test a release.
- `tests/sandbox/Test-Setup.ps1` tests setup in Windows Sandbox.
- `build/Publish-Release.ps1` builds the release zips.

## Pull requests

- Put one pack or one core change in each pull request.
- CI must pass. On a fresh Windows VM, it builds, runs the unit tests and `jumpbag pack validate`, runs the Pester tests, and round-trips the actions.
- Say what the change does on a real PC, and how you tested the rollback.
- A new hazard needs its way back written in `Hazards.cs`. A pack that causes one needs a round trip, or a reason it can't have one.
- By contributing, you agree to license your work under the [Apache License 2.0](LICENSE).

## Reporting problems

Report bugs and ideas in GitHub issues. Report security and safety problems in private, as [SECURITY.md](SECURITY.md) explains.
