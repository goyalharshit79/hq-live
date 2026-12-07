# HQ Live

HQ Live is a native Windows tray app for watching AI-agent runs on laptop A
(the primary laptop) and laptop B (the worker). It shows active and finished
runs, token usage, estimated costs, and the latest Claude and Codex plan limits.
The Projects and Today views also read the Work HQ project status, due items,
Jira issues, meeting actions, and mail from the local hub files on A.

Overview reads the live agent snapshot and builds the finished-run rows when you expand **Finished today**. In **Agents**, use **Older** and **Newer** to browse 50 runs at a time. Search and filters apply to the entire retained history.

Open **HQ Live** from Start or the tray. Closing the window hides it to the
tray. The optional compact pill keeps the running count and Claude five-hour
usage visible while you work.

## Screenshots

Light and dark screenshots to be added under `docs/screenshots/`.

- Light mode: `docs/screenshots/light.png`
- Dark mode: `docs/screenshots/dark.png`

## Architecture

```text
Laptop B (worker)        | Laptop A (primary)
                         |
Local agent sources      | Local agent sources
        |                |         |
        v                |         v
Python collector (15 s)  | Python collector (15 s)
        |                |         |
        v                |         v
agents-B.json            | agents-A.json
        |                |         |
        +---- scp ------>|         v
                         | A's cache --> Merge
   A pulls every 30 s    |                 |
   over Tailscale        |      +----------+----------+
                         |      v                     v
                         | agents.json           usage.sqlite
                         |      |                     |
                         |      +----------+----------+
                         |                 v
                         |           HQ Live tray app
```

B collects its own history. A keeps the merged history and reads the Work HQ
files locally. The collectors run as user-level logon tasks.

## Install

### Prerequisites

- Python 3.12 or later on both laptops, including `pythonw.exe` for Task
  Scheduler. The collector and statusLine script use the Python standard library.
- The .NET 10 SDK on the build machine only. The published WinUI 3 app is
  self-contained for Windows x64.
- From A, working Tailscale connectivity and noninteractive OpenSSH access to B
  as `worker`. Both initial deployment and scheduled pulls use this connection.
- The checkout on A is `E:\HQ\live`. The worker deployment lives in `D:\HQ\live`.

### 1. Build and publish on A

Run from the repo root in PowerShell. If your execution policy blocks unsigned
scripts ("running scripts is disabled on this system"), run any script below as
`powershell -NoProfile -ExecutionPolicy Bypass -File <script>`; this changes
nothing system-wide.

```powershell
Set-Location E:\HQ\live
dotnet build app\HqLive.sln -c Release
dotnet publish app\src\HqLive.App -c Release -o E:\HQ\live\dist\HQLive
```

### 2. Install the app on A

```powershell
.\scripts\install-app.ps1
```

The installer closes a running `HQLive.exe`, mirrors the publish directory to
`%LOCALAPPDATA%\Programs\HQLive`, and adds **HQ Live** to the current user's
Start menu. It updates an existing Start with Windows entry to use the installed
executable. Run it again after publishing an update. `-Source` and `-Target`
override the defaults. Use a dedicated install folder because the mirror removes
destination files that are absent from the publish directory.

### 3. Register the collector on A

```powershell
.\scripts\install-tasks-A.ps1
Start-ScheduledTask -TaskName HQLive-Collector-A
```

### 4. Deploy the collector to B

```powershell
.\scripts\deploy-B.ps1
```

Run this from A. It copies `collector\` and the B task installer to the worker
and registers `HQLive-Collector-B` there. The task starts at the next logon. To
start it immediately, run `Start-ScheduledTask -TaskName HQLive-Collector-B`
in B's logged-in PowerShell session.

### 5. Configure Claude Code's status line on A

Add the `statusLine` entry to `~/.claude/settings.json`, keeping the other
settings in that file.

```json
{
  "statusLine": {
    "type": "command",
    "command": "python E:\\HQ\\live\\statusline\\statusline.py"
  }
}
```

Open a Claude Code CLI session to let it render the status line, then launch
**HQ Live** from Start.

## How it works

- **Incremental parsing.** JSONL readers keep byte offsets and cached run
  summaries. They read complete appended lines and leave partial lines for the
  next pass. Truncated or replaced files are reparsed. OpenCode uses read-only
  SQLite queries and an incremental message watermark when the database exists.
- **Run status.** Each source interprets its own activity, completion, and error
  signals. For example, Codex needs an open turn and a rollout with a write in
  the last 90 seconds by default to report `running`. Claude can show `waiting`
  for permissions or an idle live session within the configured waiting window.
  Worker jobs use the process ID and exit code. Explicit errors or failed jobs
  show `failed`. Completed or inactive runs generally show `done`.
- **History.** `usage.sqlite` retains 14 days by default. It stores run summaries
  and daily usage by model. A merges B's available usage into its local database,
  which the app opens read-only.
- **Snapshots.** Each collector stages its JSON snapshot and atomically replaces
  the destination. A validates B's snapshot before accepting it. If the pull
  fails, A marks B offline and retains the last good snapshot as stale data.
- **Claude limits.** The app displays A's newest sample for each window. Claude
  limits refresh only when a Claude Code CLI session renders its status line
  with limit data or when Claude Desktop writes `plan-usage-history.json`.
  The card keeps the latest sample per window and shows its source and age.
  Older percentages are labeled “last reported.” The card links to Claude's
  usage page.
- **Codex limits.** A checks the signed-in Codex account every minute through
  the local Codex app-server. Session logs supply the last reported quota until
  the first account response. Both cards show remaining allowance and suppress
  a window's percentage once its reported reset has passed.
- **Agent Rules.** The sidebar page previews local Claude Code and Codex global
  instructions, user configuration, and Codex command rules. Expand a file to
  read its current contents.
- **Recall.** The sidebar page reads the hourly Recall delivery ledger
  (`recall-ledger-summary.json` and `recall-ledger.csv`) to show the overall
  status badge and report age (flagged **STALE** after 3 hours), red/amber
  InfoBar alerts, per-machine delivery/indexing counts and last capture/push/ingest
  times for A and B, and a virtualised, filterable list of pending or stuck files
  sorted by `stuck_since`, with an **Open full report** link to
  `recall-ledger.html`. Refreshes automatically on debounced file changes.

## Data sources

The paths below are defaults. A collector skips sources that are absent on
its machine. Python 3.14+ can also read Codex `.jsonl.zst` rollouts.

| Source | Laptop A | Laptop B |
| --- | --- | --- |
| Claude Code | `~/.claude/projects/*/*.jsonl`, `~/.claude/projects/*/*/subagents/agent-*.jsonl`, `~/.claude/sessions/*.json` | Same paths under B's user profile |
| Codex | `~/.codex/sessions/YYYY/MM/DD/rollout-*.jsonl*`, `~/.codex/session_index.jsonl` | Same paths under B's user profile |
| OpenCode | `~/.local/share/opencode/opencode.db` if present | `~/.local/share/opencode/opencode.db` |
| Worker jobs | `~/worker-jobs/*/meta.json` if present | `~/worker-jobs/*/meta.json`, failed-job `out.log`, and `~/.agent-orchestrator/briefs/<name>.md` for orchestrated jobs |
| Orchestrator tasks | `~/.agent-orchestrator/runs/*/meta.json` | Same path if present |
| Claude CLI limits | `E:\HQ\live\limits.json` | `D:\HQ\live\limits.json` if configured |
| Claude Desktop limits | `%LOCALAPPDATA%\Claude-Data\*\plan-usage-history.json` | Same path under B's profile if present |
| Work HQ | `E:\HQ\projects.json` for project matching, `E:\HQ\dashboard-data.json` and `E:\HQ\office.json` for the app | `hub_projects_json` if a registry is available |
| Recall ledger | `E:\HQ\recall-ledger-summary.json`, `E:\HQ\recall-ledger.csv`, and `E:\HQ\recall-ledger.html` (read-only) | Configurable via `config.json` or app settings |

## Data files

Paths in this table are relative to the data folder, `E:\HQ\live` on A and
`D:\HQ\live` on B. SQLite can also create `-wal` and `-shm` files alongside the
database.

| File | Machine | Purpose |
| --- | --- | --- |
| `agents-A.json`, `agents-B.json` | A, B respectively | Local runs, usage totals, limits, and collector heartbeat |
| `pulled/agents-B.json` | A | Last validated worker snapshot |
| `agents.json` | A | Combined snapshot consumed by the app |
| `usage.sqlite` | A and B | Merged history on A and local history on B |
| `limits.json` | Where the statusLine runs | Latest Claude CLI limit samples |
| `state/offsets.json`, `state/runs-<M>.json` | A and B | JSONL checkpoints and cached metadata and run summaries |
| `state/pull-B.json` | A | Worker connection status and last-seen information |
| `logs/collector-<M>.log` | A and B | Rotating collector log |
| `config.json`, `prices.json` | Per machine | Collector overrides and editable cost estimates |

## Privacy and zero AI tokens

HQ Live collects metadata only, including brief task and report excerpts. It
collapses whitespace and caps task excerpts at 500 characters and report excerpts
at 1,000. Full prompts, tool inputs and outputs, and transcripts stay in the
original tools' local files. The data stays on the two laptops.

**Zero AI tokens.** The collector, puller, statusLine script, and app make no
LLM or AI calls. Their only runtime network traffic is A's `scp` of
`agents-B.json` over Tailscale. Setup uses SSH and SCP to deploy the collector.

## Settings

The app saves `%LOCALAPPDATA%\HQLive\settings.json`. Its fields cover the data
and hub folders (`data_folder`, `hub_folder`), refresh interval
(`refresh_interval_seconds`, default 15), `theme`, `start_with_windows`, and
compact pill position (`pill_x`, `pill_y`). Notification fields are
`pause_notifications`, `notify_finished`, `notify_failed`, `notify_limit60`,
`notify_limit85`, and `notify_worker_offline`. Newer builds also save window
placement (`main_window`) and glass options (`reduce_transparency`, `refraction`).
The worker host setting writes `b_host` to the collector config.

Copy [config.example.json](config.example.json) to `config.json` in the data
folder to override collector defaults. Restart the collector after editing it.

| Fields | Default or role |
| --- | --- |
| `machine` | `A` in the example. The scheduled task passes its own machine ID. |
| `collect_interval_s`, `pull_interval_s` | `15` and `30` seconds. Only A pulls. |
| `running_window_s`, `waiting_max_idle_s`, `history_days` | `90` seconds, `7200` seconds, and `14` days. |
| `b_host`, `b_remote_snapshot` | `worker` and `D:/HQ/live/agents-B.json`. |
| `hub_projects_json` | Project registry path, `E:\HQ\projects.json` by default. |
| `recall_ledger_summary_json`, `recall_ledger_csv`, `recall_ledger_html` | Recall ledger report paths (`E:\HQ\recall-ledger-summary.json`, `E:\HQ\recall-ledger.csv`, `E:\HQ\recall-ledger.html` by default). |
| `claude_home`, `codex_home`, `opencode_db` | Paths to local Claude and Codex homes and the OpenCode database. |
| `jobs_dir`, `orchestrator_home`, `claude_desktop_data` | Paths to worker jobs, the orchestrator home, and Claude Desktop's local data. |

Edit [prices.json](prices.json) in the data folder to update estimated USD rates
per million tokens. The first matching model pattern wins, so put exact model
patterns before broad wildcards. OpenCode uses its reported cost when available.

## Adding a source

1. Implement the [Source protocol](collector/hqlive/source.py) in
   `collector/hqlive/sources/`. Provide `collect(ctx) -> SourceResult`.
2. Register the module in `_SOURCES` in [cli.py](collector/hqlive/cli.py).
3. Add synthetic fixtures under `collector/tests/fixtures/` and tests for the
   source's status, usage, and incremental behavior. Run `python -m pytest -q`
   from the repo root.

## Design notes

The design guide covers WinUI materials, layout, accessibility fallbacks, and
motion. The specification describes the snapshot schema and collector behavior.
[Design guide](docs/DESIGN.md) · [Specification](SPEC.md)

## Troubleshooting

- **Check source paths and heartbeat.** From `E:\HQ\live\collector`, run
  `python -m hqlive doctor`. Then check `logs\collector-<M>.log` in the data
  folder for that laptop, for example `logs\collector-A.log`.
- **Collector task is stopped.** Run `Get-ScheduledTask -TaskName HQLive-Collector-A`
  to check its state and `Start-ScheduledTask -TaskName HQLive-Collector-A` to start
  it. Use `HQLive-Collector-B` on the worker.
- **B shows offline.** Run `ssh worker hostname` on A. Check Tailscale on both
  laptops and confirm B's task is writing `D:\HQ\live\agents-B.json`.
- **Stale pill on the Overview.** The merged snapshot is over 60 seconds old.
  Check A's task and its heartbeat. A current snapshot can still show old
  limit samples or cached runs from an offline B.
- **Glass surfaces look solid.** When Windows **Transparency effects** is off,
  HQ Live uses solid surfaces. The in-app **Reduce transparency** setting also
  selects solid surfaces.
- **First build is slow.** The first .NET restore can take a while as it downloads
  WinUI and Windows App SDK packages.

## Uninstall

On A, run from the repo root.

```powershell
.\scripts\uninstall-app.ps1
.\scripts\uninstall-tasks.ps1 -Machine A
```

Pass `-Target` to `uninstall-app.ps1` if you used a custom install folder. The
script closes HQ Live and removes the installed files, Start menu shortcut, and
current user's `HQLive` startup entry. It preserves the app settings and data
folders when using the default install path.

On B, unregister the worker task in its user session.

```powershell
Stop-ScheduledTask -TaskName HQLive-Collector-B
Unregister-ScheduledTask -TaskName HQLive-Collector-B -Confirm:$false
```

Stop the corresponding task before cleaning up its data. Remove the HQ Live
`statusLine` entry from `~/.claude/settings.json` if it is no longer in use.
