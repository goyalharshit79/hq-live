# HQ Live Public Edition - STATUS

## State
Public edition implementation complete on branch `public-edition` (v0.1.0).
- Single-device (`local`) Python collector with auto-discovery (`init`, `collect`, `run`, `doctor --json`), shared writer lock, and zero runtime network/AI calls.
- Simplified WinUI 3 app (`HQLivePublic.exe`) with 5 destinations (Overview, Canvas, Agents, Projects, Settings) under isolated public identities (`%LOCALAPPDATA%\Programs\HQLivePublic`, `%LOCALAPPDATA%\HQLivePublic`).
- Per-user installer/uninstaller (`scripts/install.ps1`, `scripts/uninstall.ps1`), reboot check, smoke test script, `AGENTS.md`, `CLAUDE.md`, and GitHub Actions CI/Release workflows.

## Next
- Build and run xUnit tests on a machine with the .NET 10 SDK (`dotnet test app\tests\HqLive.Core.Tests -c Release` and `dotnet build app\HqLive.sln -c Release -p:Platform=x64`).
- Run `scripts/tests/install-smoke.ps1` in a disposable Windows x64 user profile.
- Choose public repository namespace, author identity, and license before publishing a clean root commit.

## Due
None set.

## Blockers
- `.NET 10 SDK` is not installed on this machine; C# build/xUnit tests are pending on a build-capable machine.

## Last session
- Fixed all 13 review findings (PowerShell 5.1 probe quoting, fail-closed Auto release checks, safe heartbeat JSON reader, rollback & startup reconciliation, exact uninstall/purge paths, explicit release repo, .NET 10 contract test, WinUI `--data` override separation, live device-health tick refresh) plus AGENTS.md/README.md branch and Source-mode docs on `public-edition`.
- Verified: `.venv\Scripts\python.exe -m pytest -q` (61 passed), PowerShell 5.1 AST parse (0 errors), isolated `Test-PythonCandidate` probe with `py -3` under PS 5.1, and UTF-8 BOM check on all 42 C#/XAML files.
