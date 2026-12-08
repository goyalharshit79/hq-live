# HQ Live Public Edition - STATUS

## State
Public edition implementation in progress on branch `public-edition`.
- Target: single-device (`local`) Windows x64 desktop monitor and Python collector with per-user install (`HQLivePublic`).
- Scope: Claude Code CLI, Claude Desktop enrichment, Codex rollouts and companion links, and read-only OpenCode SQLite.

## Next
- WP2: local-only collector contract, source discovery, single-writer lock, and upgraded `doctor`.
- WP3: simplified WinUI app (Overview, Canvas, Agents, Projects, Settings) under `HQLivePublic` identity.
- WP4: per-user `install.ps1` / `uninstall.ps1`, statusline data-dir flag, and smoke test script.
- WP5: agent runbook (`AGENTS.md`, `CLAUDE.md`), `README.md`, CI/release workflows, and privacy scrub.

## Due
None set.

## Blockers
- Build/xUnit verification requires a machine with the .NET 10 SDK.

## Last session
- WP1: established public-edition `.gitignore` boundaries and initialized public status tracking.
