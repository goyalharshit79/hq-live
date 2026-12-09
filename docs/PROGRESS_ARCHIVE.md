# HQ Live Public Edition progress archive

## Public edition v0.1.0 implementation

- Completed the local Python collector, isolated WinUI app, per-user install and uninstall scripts, reboot check, and GitHub Actions CI and release workflows.
- The prior review addressed PowerShell 5.1 Python probe quoting, fail-closed release verification, heartbeat parsing, rollback and startup reconciliation, uninstall and purge paths, explicit release repositories, the .NET 10 snapshot contract, app `--data` overrides, and live device-health refresh.
- Prior verification recorded 61 pytest passes, PowerShell 5.1 syntax and Python detection checks, and UTF-8 BOM checks on the C# and XAML sources.
