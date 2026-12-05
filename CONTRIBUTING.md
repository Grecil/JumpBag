# Contributing

Thanks for helping. The most useful contributions are action packs: they are how the project learns to manage more of Windows.

## Before you start

- Read the [safety rules](docs/SAFETY.md): nets, not fences. A change that adds masking, refusals or per-change prompts won't merge; one that makes a change easier to undo will.
- For a new pack, read the [pack authoring guide](docs/pack-authoring.md) and copy `docs/examples/example`.
- For changes to the core (engine, hazards, MCP server), open an issue with a short design note first.

## What belongs in JumpBag

Build what works on every PC with no setup and leads to a fix. Hand off anything that needs installs, symbols, recorded traces or expert reading to the tools made for it, such as Microsoft's [WinDbg MCP](https://devblogs.microsoft.com/performance-diagnostics/introducing-windbg-mcp-debug-with-natural-language-grounded-in-evidence/) for crash dumps and Microsoft's ETW MCP (NuGet package `Microsoft.Windows.EventTracing.MCP`) for performance traces. Don't add symbol resolution or trace parsing to JumpBag.

Also out of scope:
- Remote diagnostics over WinRM or PowerShell remoting, for now: JumpBag works on the PC it runs on.
- Any transport but stdio for the MCP server. Any local program, and possibly web pages, could reach an HTTP endpoint.
- Registry cleaners, and anything that deletes on its own. JumpBag may point out data that looks left by an uninstalled app; the person decides, one item at a time.
- Code under a licence that isn't compatible with Apache 2.0 (MIT, BSD and Apache are), and code from any source without credit. When you credit an idea, link only pages you have opened yourself.

## Development setup

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- PowerShell 7 and Pester 5 for pack tests: `Install-Module Pester -MinimumVersion 5.5.0 -Scope CurrentUser`
- A Windows VM is strongly recommended for running pack tests that change system state.
- Windows blocks script files by default. Run the repository's scripts (`skill/install.ps1`, `build/*.ps1`, `tests/sandbox/*.ps1`) as `powershell -NoProfile -ExecutionPolicy Bypass -File <script> ...`, which allows that one run without changing the policy.

```powershell
dotnet build JumpBag.slnx
dotnet test JumpBag.slnx
dotnet run --project src/JumpBag.Cli -- pack validate packs
Invoke-Pester -Path packs
```

- Sandbox action round-trips: `tests/sandbox/Invoke-RoundTrips.ps1` (`-Release <zip>` for release archives)
- Sandbox setup test: `tests/sandbox/Test-Setup.ps1`
- Release packaging: `build/Publish-Release.ps1`

## Pull requests

- One pack or one core change per pull request.
- CI must pass: build, unit tests, `jumpbag pack validate`, and Pester tests on a fresh Windows VM.
- Describe what the change does on a real machine, and how you tested rollback.
- A new hazard needs its way back written down in `Hazards.cs`, and a pack that causes one needs a round trip or a stated reason it can't have one.
- By contributing, you agree that your contribution is licensed under the [Apache License 2.0](LICENSE).

## Reporting problems

Bugs and ideas go in GitHub issues. Security or safety problems go through private reporting; see [SECURITY.md](SECURITY.md).
