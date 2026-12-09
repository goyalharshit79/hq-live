# HQ Live Public Edition progress archive

## Public edition v0.1.0 implementation

- Completed the local Python collector, isolated WinUI app, per-user install and uninstall scripts, reboot check, and GitHub Actions CI and release workflows.
- The prior review addressed PowerShell 5.1 Python probe quoting, fail-closed release verification, heartbeat parsing, rollback and startup reconciliation, uninstall and purge paths, explicit release repositories, the .NET 10 snapshot contract, app `--data` overrides, and live device-health refresh.
- Prior verification recorded 61 pytest passes, PowerShell 5.1 syntax and Python detection checks, and UTF-8 BOM checks on the C# and XAML sources.

## Previous public-edition verification

- Fixed all 13 review findings (PowerShell 5.1 probe quoting, fail-closed Auto release checks, safe heartbeat JSON reader, rollback & startup reconciliation, exact uninstall/purge paths, explicit release repo, .NET 10 contract test, WinUI `--data` override separation, live device-health tick refresh) plus AGENTS.md/README.md branch and Source-mode docs on `public-edition`.
- Verified: `.venv\Scripts\python.exe -m pytest -q` (61 passed), PowerShell 5.1 AST parse (0 errors), isolated `Test-PythonCandidate` probe with `py -3` under PS 5.1, and UTF-8 BOM check on all 42 C#/XAML files.
