# HQ Live Public Edition — Specification

Version 0.1.0 · Single-device (`local`) Windows x64 desktop monitor and Python collector.

HQ Live Public Edition is a native Windows tray app that displays local AI-agent runs, parent/child handoffs, token usage, estimated costs, and local Claude/Codex plan-limit readings. **Zero LLM calls and zero outbound network traffic at runtime.**

## 1. Architecture

```text
Local agent sources (Claude CLI/Desktop, Codex, OpenCode, optional statusline)
        │
        ▼
Python collector (hqlive run, every 15 s, stdlib-only, Task Scheduler logon task)
        │
        ├──► agents.json     (atomic snapshot, schema 1, machine = "local")
        └──► usage.sqlite    (14-day WAL history, read-only from app)
                │
                ▼
        HQLivePublic.exe     (WinUI 3 / .NET 10, unpackaged self-contained win-x64)
```

- **Collector:** Python >= 3.12, stdlib only (3.14+ adds `compression.zstd` for `.jsonl.zst` Codex rollouts). Runs in a per-user venv at `%LOCALAPPDATA%\Programs\HQLivePublic\.venv` started at logon via `pythonw.exe` under task `HQLivePublic-Collector-<SID>`.
- **App:** WinUI 3 + C# / .NET 10 (`HQLivePublic.exe`), unpackaged, self-contained `win-x64`. Reads only local files.
- **Isolation:** Uses public-only identities (`HQLivePublic`, `%LOCALAPPDATA%\Programs\HQLivePublic`, `%LOCALAPPDATA%\HQLivePublic\settings.json`, `HQ Live Public.lnk`, `Local\HQLivePublic.SingleInstance`).

### 1.1 Repository layout

```text
AGENTS.md  CLAUDE.md  README.md  SPEC.md  STATUS.md  VERSION  prices.json  config.example.json
collector/
  hqlive/__init__.py  __main__.py  cli.py  config.py  limits.py  logsetup.py
         models.py  prices.py  projects.py  snapshot.py  source.py  state.py  store.py  util.py
  hqlive/sources/claude.py  claude_desktop.py  codex.py  opencode.py
  tests/fixtures/...  tests/test_*.py
statusline/
  statusline.py  tests/test_statusline.py
scripts/
  install.ps1  uninstall.ps1  check-after-reboot.ps1  tests/install-smoke.ps1
app/HqLive.sln
  src/HqLive.Core/         (net10.0 models, readers, SQLite repository, Canvas math/layout, rules)
  src/HqLive.App/          (net10.0-windows10.0.19041.0 WinUI 3 desktop app)
  tests/HqLive.Core.Tests/ (xUnit)
docs/
  DESIGN.md  sample-agents.json
```

## 2. Collector contract

### 2.1 CLI

```text
python -m hqlive init    [--data DIR] [--json]   # create missing config.json, validate existing, probe sources
python -m hqlive collect [--data DIR]            # single pass under shared writer lock -> agents.json + usage.sqlite
python -m hqlive run     [--data DIR] [--once]   # continuous loop (or single pass)
python -m hqlive doctor  [--data DIR] [--json]   # health check (exit 0 healthy, 1 unhealthy)
python -m hqlive sources [--data DIR] [--json]   # source paths, counts, newest timestamps, and candidate decisions
```

Default `--data` is `%LOCALAPPDATA%\HQLivePublic\data`. `collect` and `run` serialize writes per data directory via an OS file lock (`state/collector.lock`).

### 2.2 Source discovery and config

One source resolver in `collector/hqlive/config.py` serves `init`, collection, `doctor`, and `sources`.

1. Explicit path in `config.json` (`claude_home`, `codex_home`, `opencode_db`, `claude_desktop_data`, or `sources.<name>.path`).
2. Tool environment variables, including `CLAUDE_CONFIG_DIR`, `CODEX_HOME`, `OPENCODE_DB`, and `XDG_DATA_HOME`. `init` records resolved paths, including environment-only locations needed by the scheduled task.
3. Known user-profile, application-data, and Windows package locations, as listed in [AGENTS.md](AGENTS.md#find-the-users-agent-data).

Source probes classify enabled inputs as `found`, `empty`, `not_installed`, or `unreadable`. A disabled input is reported as `disabled`. The installer uses exit 20 for discovery or first-pass source errors, with `-AllowNoSources` as an override. Disabling `claude_desktop` gates both Desktop side-session enrichment and Desktop quota samples; disabling `claude` gates Codex companion job scanning.

### 2.3 Incremental parsing and state

- `state/offsets.json` + `state/runs-local.json`: byte offsets, SHA-1 head/tail fingerprints, parser versions, and per-run aggregates. Partial trailing lines wait for the next pass; truncations or rewrites trigger a clean rebuild.
- Only files modified within `history_days` (default 14) are retained.
- Steady-state pass budget with no new bytes: < 200 ms, opening no unchanged transcript/rollout/SQLite files.

### 2.4 Sources

- **Claude Code (`claude.py`, `claude_desktop.py`):** Main transcripts, `subagents/agent-*.jsonl` + `.meta.json`, live PID session sidecars (`sessions/<pid>.json`), task notifications, `SendMessage` follow-ups (last 5 appended within cap), and Claude Desktop `local_*.json` `spawnedFrom`/`lastTurnReport`/`sideSessionNotes` links. Usage deduped by `message.id`.
- **Codex (`codex.py`):** Active and archived rollout JSONL (and `.jsonl.zst` when `compression.zstd` is available), `session_index.jsonl`, cumulative `token_count` daily deltas, rollout `rate_limits`, and Claude Codex companion links (`plugins/data/codex-openai-codex/state/*/jobs/task-*.json`).
- **OpenCode (`opencode.py`):** Strictly read-only SQLite (`?mode=ro`) with incremental message watermark, native `session.parent_id` linking, tool-call counts, and first-prompt / last-reply excerpt extraction.
- **Limits (`limits.py`):** Passive merge of `<data>/limits.json` (optional status line) and Claude Desktop `plan-usage-history.json`, selecting the newest sample independently per window (`five_hour`, `seven_day`).
- **Projects (`projects.py`):** Derived from normalized `cwd` basename, with Claude Desktop `Claude-Data/.../scratch-workspaces/...` mapped to `scratch`.

### 2.5 Privacy and excerpt caps

`TASK_CAP = 2000` and `REPORT_CAP = 2000` characters (`collector/hqlive/util.py`), with whitespace collapsed. Titles are capped at 120 characters (80 when derived from task text). Collector logs and `doctor` diagnostics omit transcript contents and credentials.

### 2.6 SQLite store and snapshot

- `usage.sqlite` (WAL mode, `PRAGMA user_version = 1`): tables `runs` and `usage_daily`, pruned to `history_days`. Opened read-only by the app and by `doctor`.
- `agents.json` (schema 1, written atomically via temp file + `os.replace`): `generated_at`, `machines.local`, `running`, `recent_finished` (last 24 h, max 200), `totals` (`today` and `last_7d`), `limits` (`claude`, `codex`), and `heartbeats.local`.

## 3. WinUI 3 app (`HQLivePublic.exe`)

- **Sidebar destinations:** Overview, Canvas, Agents, Projects, Settings.
- **Overview:** Running/waiting headline, single-device health indicator ("This device"), Claude & Codex quota cards (source, age, reset handling), today's tokens & cost estimate, top project, active runs (nested by parent/child), and collapsible finished-today list.
- **Canvas:** Origin-centered force-directed layout for `claude`, `codex`, and `opencode` runs, parent/child Bézier handoff edges, persistent node positions (last 200), pan/zoom/fit, and detail/handoff sheets.
- **Agents:** Search + filters (`Tool`, `Project`, `Status`, `Model`, `Date`), 50 runs per page from `usage.sqlite`.
- **Projects:** Usage cards for today and 7-day totals with per-model stacked bars, rendered immediately from snapshot totals and refined by SQLite weekly totals.
- **Settings:** Theme, glass options, Canvas sizing, refresh interval, HKCU startup (`HQLivePublic`), notifications (`Finished`, `Failed`, `Limit60`, `Limit85`, `Pause`), active data folder display (pointing persistent moves to `install.ps1 -DataDir`), editable `prices.json`, collector task restart, and installed `doctor` diagnostics.
- **Tray & Compact Pill:** Tray icon with running badge, tooltip, minimize-to-tray, single-instance activation, and optional always-on-top compact pill.

## 4. Installation and distribution

- `scripts/install.ps1 [-AppMode Auto|Release|Source] [-PythonExe <path>] [-DataDir <path>] [-EnableStatusLine]` stages binaries (verified Release ZIP by default, or Source build), swaps `%LOCALAPPDATA%\Programs\HQLivePublic` with automatic rollback on failure, creates the venv and `.pth`, seeds `prices.json` if missing, runs `hqlive init`, registers `HQLivePublic-Collector-<SID>`, waits for a new healthy heartbeat, writes `%LOCALAPPDATA%\HQLivePublic\install.json`, and creates `HQ Live Public.lnk`.
- `scripts/uninstall.ps1 [-PurgeData]` removes only owned public artifacts, task, shortcut, startup entry, and matching owned `statusLine` entry, preserving data by default.
- CI (`.github/workflows/ci.yml`) tests Python 3.12 & 3.14, xUnit, WinUI x64 build/publish, and PowerShell syntax; releases (`.github/workflows/release.yml`) package the full self-contained publish folder with SHA-256 digest on `v*` tags matching `VERSION`.
