# Contributing

Thanks for helping. The most useful contributions are action packs: they are how the project learns to manage more of Windows.

## Before you start

- Read the [safety policy](docs/SAFETY.md). It decides what can merge.
- For a new pack, read the [pack authoring guide](docs/pack-authoring.md) and copy `docs/examples/example`.
- For changes to the core (engine, policy, service, MCP server), open an issue with a short design note first.

## Development setup

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- PowerShell 7 and Pester 5 for pack tests: `Install-Module Pester -MinimumVersion 5.5.0 -Scope CurrentUser`
- A Windows VM is strongly recommended for running pack tests that change system state.

```powershell
dotnet build JumpBag.slnx
dotnet test JumpBag.slnx
dotnet run --project src/JumpBag.Cli -- pack validate packs
Invoke-Pester -Path packs
```

## Pull requests

- One pack or one core change per pull request.
- CI must pass: build, unit tests, `jumpbag pack validate`, and Pester tests on a fresh Windows VM.
- Describe what the change does on a real machine, and how you tested rollback.
- Packs with any `confirm` action need two maintainer approvals. Changes to the Never list, the policy engine or the safety policy need a maintainer vote.
- By contributing, you agree that your contribution is licensed under the [Apache License 2.0](LICENSE).

## Reporting problems

Bugs and ideas go in GitHub issues. Security or safety problems go through private reporting; see [SECURITY.md](SECURITY.md).
