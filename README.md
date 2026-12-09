# HQ Live Public Edition

A native Windows x64 tray app and local Python collector for monitoring AI coding agents on your machine. It tracks live and finished runs from **Claude Code CLI** (with optional **Claude Desktop** side-session enrichment), **Codex**, and **OpenCode**, displaying token usage, cost estimates, parent/child handoffs, an interactive Live Canvas, and local plan-limit samples — with zero AI calls and zero outbound network traffic at runtime.

## Quick setup with a coding agent

Paste this prompt into Claude Code, Codex, or another coding agent along with this repository's URL:

> Set up HQ Live Public Edition for my Windows account using this repository's AGENTS.md

The agent will follow [`AGENTS.md`](AGENTS.md) to clone the repository, verify prerequisites, install, and confirm a healthy collector heartbeat.

## One-command PowerShell install

On Windows 10 (build 17763 / 1809+) or Windows 11 x64 with **Python 3.12+**:

Until a GitHub release `v<VERSION>` exists on the repository, pass `-AppMode Source` (requires the **.NET 10 SDK**):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1 -AppMode Source
```

Once a matching GitHub release `v<VERSION>` is published, `-AppMode Auto` is the default:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1
```

- **Default (`-AppMode Auto`):** Checks for the version-matched `HQLivePublic-win-x64.zip` and `.sha256` checksum on GitHub Releases (no .NET SDK required), validates the checksum and archive before extracting (failing closed on checksum or payload errors), and prints a clear message if it falls back to `-AppMode Source` because no release was found.
- **Build from source (required until a release `v<VERSION>` exists):** `.\scripts\install.ps1 -AppMode Source` (requires .NET 10 SDK).
- **Custom local data folder:** `.\scripts\install.ps1 -DataDir "C:\Data\hqlive"` (keeps the app and scheduled collector task pointed at the same folder).
- **Optional Claude Code status line:** `.\scripts\install.ps1 -EnableStatusLine` (off by default; preserves any existing custom `statusLine` in Claude settings).
- **Unsigned release note:** If an initial release binary is unsigned, Windows Defender SmartScreen may display a prompt on first launch ("More info" -> "Run anyway").

## Prerequisites

- **Windows x64**, build 17763 (Windows 10 1809) or newer. No administrator privileges required.
- **Python 3.12+** with `venv` and `pythonw.exe` (stdlib-only at runtime; no third-party packages required).
  - **Compressed Codex rollouts (`.jsonl.zst`):** The collector checks for Python's stdlib `compression.zstd` module (available in **Python 3.14+**). On Python 3.12–3.13, uncompressed `.jsonl` rollouts work normally and `.jsonl.zst` archives are counted in `skipped_zst`.
- **.NET 10 SDK** is required when building from source (`-AppMode Source`), including until a GitHub release `v<VERSION>` exists on the repository.

## What it reads

HQ Live selects one location per source. It checks explicit `config.json` paths first, then tool environment variables, then known Windows defaults and package directories.

| Source | Data and overrides |
| --- | --- |
| **Claude Code** | `CLAUDE_CONFIG_DIR` or `%USERPROFILE%\.claude`. Project and subagent JSONL provides transcripts. Live PID files supply activity hints. Override with `claude_home`. |
| **Claude Desktop Code** | `%LOCALAPPDATA%\Claude-Data`, local/roaming Claude directories, and Claude MSIX data paths. Side-session JSON enriches matching Claude Code runs. Quota files supply optional limit readings. Override with `claude_desktop_data`. |
| **Codex CLI and desktop** | `CODEX_HOME` or the shared Windows home `%USERPROFILE%\.codex`, with package paths checked for separate stores. Dated `sessions` and `archived_sessions` contain rollouts. `session_index.jsonl` provides titles. Override with `codex_home`. |
| **OpenCode** | `OPENCODE_DB`, `XDG_DATA_HOME\opencode`, or `%USERPROFILE%\.local\share\opencode`. Reads SQLite in read-only mode and detects legacy JSON stores that need migration. Override with `opencode_db`. |
| **Claude status line** *(optional)* | `<data_dir>\limits.json` supplies Claude quota readings. |

The installer prints source status, path, count and newest timestamp. It exits **20** if it finds no usable source, finds an unreadable source, or sees first-pass source errors. Use `-AllowNoSources` to continue with warnings. The first pass also reports any found source that produced zero runs.

Run `hqlive sources` (or `sources --json`) for candidate paths and decisions. Run `hqlive doctor --json` for selected sources and the last collector heartbeat. See [Find the user's agent data](AGENTS.md#find-the-users-agent-data) for the PowerShell commands and configuration.

Ordinary ChatGPT conversations are account history. The Windows desktop app exposes no supported local chat transcript store for HQ Live. Eligible users can request an account export. The ChatGPT coding agent is Codex, whose local sessions are covered above. [ChatGPT history and data export](https://help.openai.com/en/articles/7260999-exporting-your-chatgpt-history-and-data) ? [Windows desktop app and Codex home](https://learn.chatgpt.com/docs/windows/windows-app#share-config-auth-and-sessions-with-wsl)

## Where it writes

All installed files and runtime data stay inside your Windows user profile:

- **Program files & venv:** `%LOCALAPPDATA%\Programs\HQLivePublic\` (`app\HQLivePublic.exe`, `collector\hqlive\`, `statusline\statusline.py`, `.venv\`)
- **App preferences, manifest & logs:** `%LOCALAPPDATA%\HQLivePublic\` (`settings.json`, `install.json`, `logs\app.log`)
- **Collector data (default):** `%LOCALAPPDATA%\HQLivePublic\data\` (`agents.json`, `usage.sqlite`, `config.json`, `prices.json`, `state\`, `logs\collector-local.log`, optional `limits.json`)
- **Scheduled task:** Current-user logon task `HQLivePublic-Collector-<SID>` (limited privilege, restarts on failure, runs on battery)
- **Start Menu shortcut:** `%APPDATA%\Microsoft\Windows\Start Menu\Programs\HQ Live Public.lnk`

## Privacy and data boundaries

- **Local only, zero AI tokens:** At runtime the collector, status-line helper, and WinUI app make zero LLM calls and zero outbound network requests.
- **Stored excerpts:** To populate the detail drawer and Canvas handoff inspector, the collector stores run titles (up to 120 chars), local working directories and source paths, and whitespace-collapsed **task and report excerpts of up to 2,000 characters each** (`TASK_CAP` and `REPORT_CAP` in `collector/hqlive/util.py`). Because 2,000 characters is generous, a short prompt or reply can fit in full inside `agents.json` and `usage.sqlite`. Everything remains on your local disk.
- **Redacted diagnostics:** Collector logs and `hqlive doctor --json` record file locations and exception types without quoting transcript text or credentials.

## Views

- **Overview:** Running/waiting count, single-device collector health ("This device"), Claude & Codex quota cards (with source, age, and reset handling), today's token & cost summary, active runs with subagent nesting, and collapsible finished-today list.
- **Canvas:** Origin-centered force-directed graph of active runs and recently finished trees (30 min), with tool shapes/tints, parent-child handoff curves, pan/zoom, and persistent node positions.
- **Agents:** Searchable, paginated (50/page) 14-day run history backed by read-only `usage.sqlite`, filterable by tool, project, status, model, and date range.
- **Projects:** Per-project today and 7-day token totals with per-model share bars (derived automatically from normalized working-directory basenames and Claude scratch workspaces).
- **Settings:** Theme, glass preferences, refresh interval, notifications (finished, failed, 60% / 85% 5-hour Claude usage thresholds), editable `prices.json`, collector status, task restart, and diagnostics.

## Configuration

Edit `<data_dir>\config.json` (see [`config.example.json`](config.example.json)) to change polling intervals, retention (`history_days`), explicit source paths, or disable individual sources (`"sources": {"codex": false}`). Edit `<data_dir>\prices.json` to adjust estimated USD rates per million tokens.

## Verification and troubleshooting

```powershell
# Run installed diagnostics
$m = Get-Content (Join-Path $env:LOCALAPPDATA 'HQLivePublic\install.json') -Raw | ConvertFrom-Json
& $m.python_exe -I -m hqlive doctor --data $m.data_dir --json

# Verify recovery after reboot
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\check-after-reboot.ps1
```

## Uninstall

Removes the scheduled task, installed binaries, venv, Start Menu shortcut, startup entry, and any installer-owned Claude `statusLine` entry while preserving your history, config, prices, and preferences:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\uninstall.ps1
```

Pass `-PurgeData` to also remove the default public-owned data directory (`%LOCALAPPDATA%\HQLivePublic\data`). Running `uninstall.ps1` twice is safe.

## Documentation

- [Agent setup runbook](AGENTS.md)
- [Specification](SPEC.md)
- [Design guide](docs/DESIGN.md)
