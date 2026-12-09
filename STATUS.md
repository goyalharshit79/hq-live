# HQ Live Public Edition - STATUS

## State
Public edition implementation complete on branch `main` (v0.1.0).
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
- Implemented Windows source discovery, saved source paths, counts and hints, and install exit 20 on source failures on `feat/source-discovery`.
- Verified 69 Python tests, 3 targeted Python 3.14 tests, and PowerShell 5.1 parsing plus synthetic installer source-gate checks.
- The sandbox denied writes to the linked worktree Git index. Changes remain in the checkout.
