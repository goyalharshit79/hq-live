# HQ Live â€” Specification

Version 1 Â· 2026-11-25 Â· Owner: Harshit Â· Repo: `E:\HQ\live` (git, branch `main`, feature branches per phase)

HQ Live is a native Windows tray app that shows, live, every AI-agent run on laptop A and laptop B,
plus Claude/Codex plan limits, token usage, and (since it **replaces the Work HQ artifact dashboard**)
the hub's projects, due items, Jira, meeting actions and mail. **Zero LLM calls at runtime.**

## 0. Decisions (from Harshit, 2026-11-25)

| Topic | Decision |
|---|---|
| Name | HQ Live |
| Dashboard | Replaces the claude.ai Work HQ artifact entirely. The brief skill keeps gathering Jira/mail/actions into `E:\HQ\office.json` and runs `hq.py build`, but stops publishing the artifact (Phase 4). |
| Toolchain | .NET 10 SDK only (.NET 8 is out of support). WinUI 3 / Windows App SDK latest stable via NuGet. Ask before anything else. |
| Limits | New minimal statusLine writes `limits.json`; desktop `plan-usage-history.json` also read; newest wins. |
| Cadence | Collector every 15 s on A and B; A pulls B every 30 s. |
| History | 14 days in `usage.sqlite`. |
| Compact pill | Yes. |

## 1. Architecture

```
 Laptop B (user goyal)                         Laptop A (user Harshit)
 â”Œâ”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”                 â”Œâ”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”
 â”‚ hqlive run --machine B    â”‚   scp (A pulls) â”‚ hqlive run --machine A                   â”‚
 â”‚  every 15 s: sources â†’    â”‚ â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â–º â”‚  every 15 s: sources â†’ agents-A.json     â”‚
 â”‚  D:\HQ\live\agents-B.json â”‚   every 30 s    â”‚  every 30 s: pull agents-B.json (thread) â”‚
 â”‚  D:\HQ\live\state\        â”‚                 â”‚  merge â†’ agents.json + usage.sqlite      â”‚
 â””â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”˜                 â”‚                                          â”‚
                                               â”‚ statusline.py â†’ limits.json              â”‚
                                               â”‚ HQ Live app (reads files only)           â”‚
                                               â””â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”˜
```

- Collector: Python â‰¥3.12, **stdlib only** (A has 3.12.10, B has 3.14.2). One long-running process per machine,
  started by Task Scheduler at logon via `pythonw.exe`, restart on failure.
- App: WinUI 3 + C# / .NET 10, MVVM (CommunityToolkit.Mvvm), unpackaged, self-contained, win-x64.
  Reads only local files. No network, no telemetry, no AI.
- All data under the data folder `E:\HQ\live` (A) / `D:\HQ\live` (B). Data files are git-ignored.

### 1.1 Repo layout

```
E:\HQ\live\
  SPEC.md  README.md  STATUS.md  .gitignore  prices.json  config.example.json
  collector\
    hqlive\__init__.py  __main__.py  cli.py  config.py  models.py  state.py  snapshot.py
    hqlive\store.py  merge.py  pull.py  limits.py  projects.py  prices.py  util.py  logsetup.py
    hqlive\sources\claude.py  codex.py  opencode.py  jobs.py  orchestrator.py
    tests\fixtures\...  tests\test_*.py
  statusline\statusline.py  tests\
  scripts\install-tasks-A.ps1  install-tasks-B.ps1  deploy-B.ps1  uninstall-tasks.ps1
  app\HqLive.sln
    src\HqLive.Core\        (net10.0, data layer: models, snapshot reader, sqlite reader, formatting, notification rules)
    src\HqLive.App\         (net10.0-windows10.0.19041.0, WinUI 3 UI)
    tests\HqLive.Core.Tests\ (xUnit)
  docs\sample-agents.json   (canonical sample snapshot, used by app tests and design work)
```

Data files (git-ignored): `agents.json`, `agents-A.json`, `agents-B.json`, `limits.json`, `usage.sqlite`,
`state\*.json`, `logs\*.log`, `config.json`.

## 2. Collector

### 2.1 CLI

```
python -m hqlive run      --machine A|B [--data DIR] [--once]   # loop (or one pass)
python -m hqlive collect  --machine A|B [--data DIR]            # one collection pass, writes agents-<M>.json
python -m hqlive pull     [--data DIR]                          # A only: one pull + merge
python -m hqlive doctor   [--data DIR]                          # prints source paths found, last heartbeat, errors
```

`run --machine A` = collect every `collect_interval_s` (15) + pull/merge every `pull_interval_s` (30) in a worker
thread (pull never blocks collection). `run --machine B` = collect only.

### 2.2 Config â€” `<data>\config.json` (optional; defaults below; `config.example.json` committed)

```json
{
  "machine": "A",
  "collect_interval_s": 15,
  "pull_interval_s": 30,
  "running_window_s": 90,
  "waiting_max_idle_s": 7200,
  "history_days": 14,
  "b_host": "worker",
  "b_remote_snapshot": "D:/HQ/live/agents-B.json",
  "hub_projects_json": "E:\\HQ\\projects.json",
  "claude_home": "%USERPROFILE%\\.claude",
  "codex_home": "%USERPROFILE%\\.codex",
  "opencode_db": "%USERPROFILE%\\.local\\share\\opencode\\opencode.db",
  "jobs_dir": "%USERPROFILE%\\worker-jobs",
  "orchestrator_home": "%USERPROFILE%\\.agent-orchestrator",
  "claude_desktop_data": "%LOCALAPPDATA%\\Claude-Data"
}
```

Sources whose path does not exist are skipped silently (recorded in heartbeat `sources` as `"absent"`).

### 2.3 Incremental parsing and state

- `state\offsets.json`: per JSONL file `{path: {size, mtime, offset, inode_hint}}`. Read only bytes after `offset`;
  only consume complete lines (keep partial tail for next pass). If `size < offset` (truncated/rotated) â†’ re-read from 0
  and replace that run's aggregates.
- `state\runs-<M>.json`: per-run aggregates needed to continue incrementally (token sums, seen message ids for
  Claude dedupe â€” keep only the last 500 ids per run, tool-call count, first/last timestamps, excerpts, open turn flags).
- First run on a machine: parse only files with mtime within `history_days` (14 d). Older files are ignored.
- Budget: a steady-state pass with no new bytes must take < 200 ms and touch no file contents.
- Never copy transcript content beyond the excerpt limits (Â§2.6).

### 2.4 Run model (shared by all sources)

```jsonc
{
  "id": "claude:A:3f2câ€¦",            // "<tool>:<machine>:<native id>[/<child id>]"
  "tool": "claude",                  // claude | codex | opencode | job | orchestrator
  "kind": "session",                 // session | subagent | turn | job | task
  "machine": "A",
  "status": "running",               // running | waiting | done | failed
  "status_detail": "busy",           // free text: busy, idle, end_turn, interrupted, exit 1, dead, error: <name>
  "title": "Build HQ Live",          // â‰¤ 120 chars
  "project": "HQ",                   // projects.json name matched by longest cwd prefix, else last path segment of cwd
  "cwd": "E:\\HQ\\live",
  "branch": "main",
  "model": "claude-opus-5-5",        // last model seen; "models" lists all
  "models": ["claude-opus-5-5"],
  "effort": "medium",                // if known, else null
  "entrypoint": "claude-desktop",    // claude-desktop | cli | vscode | codex_vscode | Codex Desktop | opencode | null
  "started_at": "2026-11-25T14:02:11+05:30",
  "updated_at": "2026-11-25T14:20:40+05:30",
  "ended_at": null,
  "duration_s": 1109,
  "tokens": {"input": 0, "output": 0, "cache_read": 0, "cache_write": 0, "reasoning": 0, "total": 0},
  "cost_usd": 1.23,                  // number or null
  "cost_source": "estimate",         // estimate (prices.json) | source (tool-reported, e.g. OpenCode) | null
  "tool_calls": 42,
  "parent_id": null,
  "children": ["claude:A:3f2câ€¦/agent-a7a5â€¦"],
  "task_excerpt": "â€¦",               // â‰¤ 500 chars
  "report_excerpt": "â€¦",             // â‰¤ 1000 chars
  "source_path": "C:\\Users\\Harshit\\.claude\\projects\\E--HQ\\3f2câ€¦.jsonl"
}
```

All times: ISO-8601 with local offset (both laptops are IST, +05:30). `tokens.total` = input + output + cache_read + cache_write
(reasoning is informational, already inside output where the source says so).

Status rules (common): **running** if the source's own live signal says busy, or the file was written within
`running_window_s` (90) and has no end marker; **waiting** where detectable (below); **failed** if the source reports an
error/abort/non-zero exit/dead process; otherwise **done**.

### 2.5 Sources (formats verified on real files, 2026-11-25)

#### a. Claude Code â€” `claude.py` (A and B)

- Files: `<claude_home>\projects\<encoded-cwd>\<sessionId>.jsonl` (main) and
  `<claude_home>\projects\<encoded-cwd>\<sessionId>\subagents\agent-<agentId>.jsonl` (+ `agent-<agentId>.meta.json`).
  Encoded cwd replaces `:` `\` `_` and space with `-`; **do not decode it** â€” take `cwd` from the lines.
- Line `type`s to use: `user`, `assistant`, `attachment`, `system`, `custom-title`, `agent-name`. Ignore all others
  (`api-request*`, `file-history-*`, `queue-operation`, â€¦) without parsing beyond `type`.
- Common keys: `uuid`, `parentUuid`, `isSidechain`, `timestamp`, `sessionId`, `cwd`, `version`, `gitBranch`,
  `entrypoint`, `agentId` (subagent lines only).
- Tokens: `assistant.message.usage` â€” `input_tokens`, `output_tokens`, `cache_read_input_tokens`,
  `cache_creation_input_tokens` (â†’ cache_write), `output_tokens_details.thinking_tokens` (â†’ reasoning),
  `cache_creation.ephemeral_5m_input_tokens` / `ephemeral_1h_input_tokens` (kept per run for pricing).
  **Dedupe by `message.id`**: several lines share one id (one per content block) with identical usage â€” count once.
- Model: `assistant.message.model`; effort: `assistant.effort` if present.
- Tool calls: count `tool_use` blocks in `assistant.message.content[]` (deduped per block id).
- Title: latest `custom-title` line's title if present, else `agent-name`, else first human prompt (first 80 chars,
  single line). Human prompt = `user` line with `origin.kind == "human"` and string content or first text block.
- Task excerpt: first human prompt, â‰¤ 500 chars. Report excerpt: text of the last `assistant` text block, â‰¤ 1000 chars.
- Subagent runs: each `subagents\agent-<agentId>.jsonl` is a run, kind `subagent`, id `claude:<M>:<sessionId>/agent-<agentId>`,
  parent = the session run. From `agent-<agentId>.meta.json`: `agentType`, `description` (â†’ title), `model`,
  `toolUseId`. Task excerpt = `input.prompt` of the parent's `Agent` tool_use whose `id == toolUseId` (â‰¤ 500).
  Tokens/model from the subagent's own assistant lines.
- Subagent completion: in the parent file, an `attachment` line with `attachment.type == "queued_command"` and
  `commandMode == "task-notification"` (or `user` line with `origin.kind == "task-notification"`) whose XML text has
  `<task-id>` = agentId, `<status>` (completed | failed | killed â€¦), `<result>` (â†’ report excerpt â‰¤ 1000),
  `<usage>`. completed â†’ done; failed/killed/error â†’ failed. Parse the XML tags with a tolerant regex, not an XML parser.
- Live state: `<claude_home>\sessions\<pid>.json` â€” keys `sessionId`, `cwd`, `name`, `status` (`busy` | `idle`),
  `updatedAt`. If that pid is alive (use `OpenProcess` via ctypes or `tasklist /FI "PID eq n"` once per pass for all pids):
  `busy` â†’ running; `idle` â†’ **waiting** if last activity < `waiting_max_idle_s` (2 h), else done (detail `idle`).
  If no live file / pid dead: running if written < 90 s and last assistant `stop_reason != "end_turn"`, else done.
  A permission prompt (`attachment.type == "command_permissions"` after the last assistant line) â†’ waiting.
- Desktop scratch sessions (cwd under `â€¦\Claude-Data\â€¦\scratch-workspaces\â€¦`) â†’ project `scratch`.

#### b. Codex â€” `codex.py` (A and B)

- Files: `<codex_home>\sessions\YYYY\MM\DD\rollout-<ISO>-<uuid>.jsonl`. `.jsonl.zst` files: read only if the
  interpreter has `compression.zstd` (3.14+, i.e. B); otherwise skip and list in heartbeat `skipped_zst` count.
- Every line: `{timestamp, type, payload, â€¦}`.
- `session_meta`: `payload.id` (run native id), `payload.cwd`, `payload.originator` (â†’ entrypoint), `payload.cli_version`,
  `payload.git.branch` (optional), model fallback `payload.base_instructions.provenance.model`.
- `turn_context`: `payload.model`, `payload.effort`, `payload.cwd` (latest wins).
- Tokens: `event_msg` with `payload.type == "token_count"` â†’ `payload.info.total_token_usage` is **cumulative per thread**:
  keep the latest. Mapping: cache_read = `cached_input_tokens`; input = `input_tokens âˆ’ cached_input_tokens`;
  cache_write = `cache_write_input_tokens`; output = `output_tokens`; reasoning = `reasoning_output_tokens`;
  total = input + output + cache_read + cache_write. For per-day usage, use the delta between consecutive
  cumulative values, attributed to the event's date. `payload.info` may be null â€” skip.
- Codex plan limits: latest `payload.rate_limits.primary` (`window_minutes` 300) and `.secondary` (10080):
  `used_percent`, `resets_at` â†’ snapshot `limits.codex` (machine-tagged, newest wins).
- Turns: `event_msg` `task_started` (`turn_id`), `task_complete` (`turn_id`, `last_agent_message` â†’ report excerpt â‰¤ 1000),
  `turn_aborted` (`reason`). Open turn (started, no complete/aborted) + file written < 90 s â†’ running;
  last turn aborted â†’ done with detail `interrupted` (failed only if reason indicates an error);
  otherwise done.
- Title: `<codex_home>\session_index.jsonl` (`id`, `thread_name`) if present, else first `user_message` (80 chars).
  Task excerpt: first `event_msg.user_message.message` â‰¤ 500.
- Tool calls: count `response_item` with `payload.type` in (`function_call`, `custom_tool_call`, `local_shell_call`).

#### c. OpenCode â€” `opencode.py` (B; A if present)

- SQLite at `opencode_db`, open with `file:â€¦?mode=ro` URI, `timeout=2`. Never write. Reuse the logic of
  `D:\Projects\oc-usage\oc_usage.py` (`import_call` lines 231â€“262, `harvest_source` 264â€“302) â€” copy the query shapes, not the module.
- Incremental: watermark on `message.time_updated` (ms epoch) minus 15 min overlap, upsert by message id in state.
- Without a global update index, filter the update timestamp within the indexed creation-time window, or within
  the last 4,096 rowids if there is no global creation-time index. Also query new/recently updated sessions and
  check cached latest assistant IDs by primary key. This avoids a full message-table scan; edits to older,
  non-latest messages in untouched sessions outside those bounds may not be detected.
- Reconcile cached IDs for touched sessions and verify the cached latest assistant ID for untouched sessions
  when the database changes. Deleted messages no longer affect the run, but their observed daily usage is retained.
- Run = row of `session` (id, `parent_id` â†’ parent run, `directory` â†’ cwd, `title` â†’ title, `model` JSON `.id`,
  `time_created`, `time_updated`). Job link: title regex `^([A-Za-z0-9_-]{1,64}) \| ` â†’ job name; set the job run as parent.
- Tokens per assistant message `data`: `tokens.input`, `tokens.output`, `tokens.reasoning`, `tokens.cache.read`,
  `tokens.cache.write`; `cost` (â†’ cost_usd, cost_source `source`); `modelID`, `providerID`; `time.created`, `time.completed`;
  `error.name` â†’ failed.
- Status: newest assistant message without `time.completed` and session updated < 90 s â†’ running; error on last
  message â†’ failed; else done. Tool calls: count `part` rows with `json_extract(data,'$.type') = 'tool'`.

#### d. Jobs and orchestrator â€” `jobs.py`, `orchestrator.py`

- run-on-worker jobs (B): `<jobs_dir>\<name>\meta.json` keys `name`, `command`, `workdir`, `start`, `end`,
  `exitCode`, `pid` (times `YYYY-MM-DD HH:MM:SS`, local). end null + pid alive â†’ running; end null + pid dead â†’ failed
  (`dead`); end null + no pid after 60 s â†’ failed (`failed to start`); exitCode 0 â†’ done; else failed (`exit N`).
  Title = name; task excerpt = command (â‰¤ 500); report excerpt = last 1000 chars of `out.log` **only for failed jobs**.
  Read `meta.json` only when its mtime changed.
- worker-orch jobs are jobs named `orch-<yyyymmddHHmmss>`; task excerpt from
  `<orchestrator_home>\briefs\<name>.md` (â‰¤ 500). kind `job`, tool `orchestrator`.
- Orchestrator runs on A: `<orchestrator_home>\runs\*\meta.json` â€” **inspect real files first** (hq.py already reads
  them; reuse its field mapping) â†’ tool `orchestrator`, kind `task`.

#### e. Limits â€” `limits.py`

- `<data>\limits.json` written by the statusLine (Â§4).
- Desktop app: `<claude_desktop_data>\*\plan-usage-history.json` â€” reuse hq.py's reader (inspect real file first).
- Merge: per window (`five_hour`, `seven_day`) take the sample with the newest `captured_at`.
  Output `limits.claude = {five_hour: {used_pct, resets_at}, seven_day: {â€¦}, as_of, source}`.

### 2.6 Privacy

Metadata only. Excerpts: task â‰¤ 500 chars, report â‰¤ 1000 chars, collapsed whitespace. Never store full prompts,
tool inputs/outputs, file contents or transcripts. Everything stays under the data folder; the only network
traffic is A's `scp` of `agents-B.json` over Tailscale.

### 2.7 Store â€” `usage.sqlite` (A: merged history of A + B; B: own history)

```sql
CREATE TABLE runs (id TEXT PRIMARY KEY, tool TEXT, kind TEXT, machine TEXT, status TEXT, status_detail TEXT,
  title TEXT, project TEXT, cwd TEXT, branch TEXT, model TEXT, effort TEXT, entrypoint TEXT,
  started_at TEXT, updated_at TEXT, ended_at TEXT, duration_s INTEGER,
  input INTEGER, output INTEGER, cache_read INTEGER, cache_write INTEGER, reasoning INTEGER, total INTEGER,
  cost_usd REAL, cost_source TEXT, tool_calls INTEGER, parent_id TEXT,
  task_excerpt TEXT, report_excerpt TEXT, source_path TEXT);
CREATE TABLE usage_daily (run_id TEXT, day TEXT, model TEXT, tool TEXT, machine TEXT, project TEXT,
  input INTEGER, output INTEGER, cache_read INTEGER, cache_write INTEGER, reasoning INTEGER, total INTEGER,
  cost_usd REAL, PRIMARY KEY (run_id, day, model));
CREATE INDEX runs_updated ON runs(updated_at); CREATE INDEX usage_day ON usage_daily(day);
PRAGMA journal_mode=WAL; PRAGMA user_version=1;
```

Upsert per pass; prune rows with `updated_at`/`day` older than `history_days`. Writes in one transaction per pass.
The app opens it read-only (`Mode=ReadOnly`).

### 2.8 Snapshots

`agents-<M>.json` (per machine) and `agents.json` (A, merged) share this schema. Write to `<file>.tmp` then
`os.replace`. Readers must tolerate a missing file.

```jsonc
{
  "schema": 1,
  "generated_at": "2026-11-25T14:20:45+05:30",
  "machines": {
    "A": {"online": true, "last_seen": "â€¦", "stale": false, "offline_since": null},
    "B": {"online": false, "last_seen": "2026-11-25T13:02:10+05:30", "stale": true, "offline_since": "2026-11-25T13:02:40+05:30",
          "collector_ok": false}
  },
  "running":         [ /* Run objects with status running or waiting, newest first */ ],
  "recent_finished": [ /* done/failed runs with ended_at or updated_at within 24 h, newest first, max 200 */ ],
  "totals": {
    "today":  {"by_tool": {"claude": {"total": 0, "cost_usd": 0}, "codex": {â€¦}, "opencode": {â€¦}},
               "by_project": [{"project": "HQ", "total": 0, "cost_usd": 0, "by_model": {"claude-opus-5-5": 0}}],
               "by_model": [{"model": "â€¦", "tool": "â€¦", "total": 0, "cost_usd": 0}]},
    "last_7d": { /* same shape */ }
  },
  "limits": {
    "claude": {"five_hour": {"used_pct": 41, "resets_at": "â€¦"}, "seven_day": {"used_pct": 12, "resets_at": "â€¦"},
               "as_of": "â€¦", "source": "statusline|desktop"},
    "codex":  {"primary": {"used_pct": 20, "window_minutes": 300, "resets_at": "â€¦"},
               "secondary": {"used_pct": 5, "window_minutes": 10080, "resets_at": "â€¦"}, "as_of": "â€¦", "machine": "A"}
  },
  "heartbeats": {
    "A": {"last_pass": "â€¦", "pass_ms": 38, "version": "1.0.0", "sources": {"claude": "ok", "codex": "ok",
          "opencode": "absent", "jobs": "absent", "orchestrator": "ok", "limits": "ok"}, "errors": [], "skipped_zst": 81},
    "B": { â€¦ }
  }
}
```

Subagent runs appear in `running`/`recent_finished` like any run (with `parent_id`); parents list `children`.

### 2.9 Pull and merge (A) â€” `pull.py`, `merge.py`

- Every 30 s: `scp -B -o BatchMode=yes -o ConnectTimeout=5 worker:D:/HQ/live/agents-B.json` to a unique staging file in
  `pulled\`, with a hard timeout of 15 s. Validate schema 1, worker identity, and the snapshot shape before replacing
  `pulled\agents-B.json`. Failed validation preserves the last good cache and surfaces an error in A's merged heartbeat.
- Use a shared OS-level lock at `state\publication.lock` for cache/state publication and merged snapshot writes.
  Keep the network transfer outside the lock and stage atomic JSON writes under unique names.
- Online = last pull succeeded. On first failure set `offline_since`; keep the last pulled data with `stale: true`.
  `collector_ok` = B's `heartbeats.B.last_pass` within 90 s of the pull time.
- Merge = A runs âˆª B runs (ids are machine-prefixed), recompute totals from `usage.sqlite` after upserting B's runs
  and B's `usage_daily` rows (B snapshot includes `usage_daily_recent`: its `usage_daily` rows for the last 2 days).
  Limits: Claude from A; Codex newest of A/B.
- Merge runs after every A collect pass and after every pull.

### 2.10 Logging and robustness

`logs\collector-<M>.log`, `RotatingFileHandler` 1 MB Ã— 5. A source that raises is logged with traceback, its
heartbeat entry becomes `"error: <msg>"`, other sources continue. The loop never exits on a source error.

### 2.11 Costs â€” `prices.json` (user-editable, committed with initial values)

USD per 1M tokens, keys are fnmatch patterns, first match wins:
```json
{"_note": "Estimates only. Edit freely.",
 "models": [{"match": "claude-opus-*", "input": 0, "output": 0, "cache_read": 0, "cache_write_5m": 0, "cache_write_1h": 0},
            {"match": "gpt-*", "input": 0, "output": 0, "cache_read": 0, "cache_write": 0}]}
```
Initial values are filled in by the main session from current published pricing. Unknown model â†’ cost null.
OpenCode uses its own `cost` (cost_source `source`). UI always labels costs "estimate".

## 3. Unattended running

- `scripts\install-tasks-A.ps1`: registers Task Scheduler task `HQLive-Collector-A` for the current user:
  trigger At logon (+30 s delay), action `pythonw.exe -m hqlive run --machine A --data E:\HQ\live` with
  working dir `E:\HQ\live\collector`, settings: restart every 1 min up to 999 times, no execution time limit,
  start when available, run on battery, don't stop on battery, ignore new instance. No admin needed.
- `scripts\deploy-B.ps1`: copies `collector\` to `worker:D:/HQ/live/collector/` with `scp -r` (or git pull if a clone
  exists), then runs `install-tasks-B.ps1` over ssh (same task, `HQLive-Collector-B`, B's pythonw, `--data D:\HQ\live`).
  Registering over ssh: use `Register-ScheduledTask` with the logged-in user principal, `-LogonType Interactive`; if that
  fails from ssh, fall back to `schtasks /Create /SC ONLOGON /RL LIMITED` and report.
- `scripts\uninstall-tasks.ps1 [-Machine A|B]`.
- App "Start with Windows": HKCU `Software\Microsoft\Windows\CurrentVersion\Run` value `HQLive` â†’
  `"<exe>" --minimized`.

## 4. statusLine â€” `statusline\statusline.py`

- Settings (added once, by the main session with approval already given): `~/.claude/settings.json`
  `"statusLine": {"type": "command", "command": "python E:\\HQ\\live\\statusline\\statusline.py"}`.
- Reads stdin JSON. If `rate_limits.five_hour` / `rate_limits.seven_day` present (`used_percentage`, `resets_at`),
  writes `E:\HQ\live\limits.json` atomically: `{"source": "statusline", "captured_at": now, "five_hour": {...}, "seven_day": {...}}`.
  Missing fields â†’ keep previous values for that window.
- Prints one line: `<model display name> Â· 5h 41% Â· wk 12%` (omit parts that are unknown). Must finish < 150 ms,
  never raise (any error â†’ print model name or empty line), never block on file locks (best-effort write).
- pytest tests with sample stdin payloads (with and without rate_limits).

## 5. App â€” WinUI 3

### 5.1 Projects and packages

- `HqLive.App`: `net10.0-windows10.0.19041.0`, `<UseWinUI>true</UseWinUI>`, `<WindowsPackageType>None</WindowsPackageType>`,
  `<WindowsAppSDKSelfContained>true</WindowsAppSDKSelfContained>`, `<SelfContained>true</SelfContained>`,
  `<RuntimeIdentifier>win-x64</RuntimeIdentifier>`, `<Nullable>enable</Nullable>`.
  Packages: Microsoft.WindowsAppSDK (latest stable), CommunityToolkit.Mvvm, H.NotifyIcon.WinUI (tray),
  Microsoft.Data.Sqlite. Ask before adding any other package.
- `HqLive.Core`: `net10.0`, no UI. Models (mirror Â§2.4/Â§2.8), `SnapshotReader`, `HistoryRepository` (sqlite read-only:
  search/filter runs, per-project/per-model totals), `HubReader` (E:\HQ\dashboard-data.json + office.json),
  `Formatters` (tokens 1.2k / 3.4M, durations, "12 s ago"), `NotificationRules` (pure diff of two snapshots â†’ events),
  `SettingsStore` (JSON at `%LOCALAPPDATA%\HQLive\settings.json`).
- `HqLive.Core.Tests`: xUnit; tests against `docs\sample-agents.json`, a generated sample sqlite, and a sample
  dashboard-data.json/office.json (copied and anonymised from real files).
- Startup reads the active and recent runs, limits, and precomputed totals from the collector snapshot. Overview queries only today's SQL aggregate if the snapshot lacks it. Projects loads today and seven-day aggregates, Projects and Today load hub inputs, and Canvas loads pricing when opened. Debounced file notifications and periodic metadata checks refresh changed inputs.
- Agents queries 50 runs per page from SQLite, with filters applied before paging and results ordered by update time and ID. The grouped ListView keeps its virtualizing panel, and the app releases its current page when leaving Agents.
- Build: `dotnet build app\HqLive.sln -c Release`; publish: `dotnet publish app\src\HqLive.App -c Release -o E:\HQ\live\dist\HQLive`.

### 5.2 Data flow

`FileSystemWatcher` on the data folder (`agents.json`, `limits.json`) + `E:\HQ` (`dashboard-data.json`, `office.json`),
debounced 500 ms, plus a fallback timer (settings: refresh interval, default 15 s). Reads on a background thread,
retries 3Ã— on sharing violations, swaps the view-model state on the UI thread. Elapsed times tick every 1 s locally.
No network calls of any kind.

### 5.3 Design system

> Superseded by docs/DESIGN.md (liquid glass, minimal) on 2026-11-25. The text below is kept for history.


- Backdrop: `MicaBackdrop { Kind = MicaKind.BaseAlt }` on the main window. Cards and the detail pane: in-app
  `AcrylicBrush` (TintOpacity â‰ˆ 0.15 light / 0.25 dark, TintLuminosityOpacity â‰ˆ 0.6, FallbackColor = card neutral).
- Glass edge: 1 px `BorderBrush` hairline (light `#8CFFFFFF` â‰ˆ 55 %, dark `#14FFFFFF` â‰ˆ 8 %), a faint top inner
  highlight (1 px top border `#33FFFFFF` light / `#0DFFFFFF` dark, via a layered Border), `ThemeShadow` with
  Translation Z = 8 (low). CornerRadius 8 controls, 12 cards.
- Palette (theme resources, both themes defined): neutral greys with a slight cool bias.
  Accent dusty slate-blue: light `#5B6B82`, dark `#8E9DB4` (override `SystemAccentColor*` app-wide).
  Status: sage running light `#7A9A7E` / dark `#93B096`; sand waiting `#B8A074` / `#C9B48A`; clay failed
  `#B0705E` / `#C48976`; grey done `#8A8F98` / `#7D828B`. Status shown as 8 px dots or thin pills only.
- No neon, glow, saturated colour, decorative gradient or emoji anywhere.
- Type: Segoe UI Variable (default), Fluent type ramp (Title / Subtitle / BodyStrong / Body / Caption).
  All numbers: `Typography.NumeralAlignment="Tabular"` (or `FontFeatures` tnum). Cascadia Mono only for ids/paths.
- Icons: Segoe Fluent Icons glyphs, monochrome. Tool glyphs: Claude, Codex, OpenCode, job, orchestrator get distinct
  Fluent glyphs (no brand logos).
- Motion: default Fluent transitions only; if `UISettings.AnimationsEnabled == false`, disable custom transitions.
- Theme: follow system; Settings override System / Light / Dark (`RequestedTheme` on the root).
- Accessibility: full keyboard navigation, visible focus, `AutomationProperties.Name` on every interactive control,
  min window 720Ã—480, text scales with system text size.

### 5.4 Screens

**Tray** (H.NotifyIcon): monochrome glyph icon with a small running-count badge (render 16/20/24/32 px icons at runtime
or pre-render 0â€“9 and 9+). Tooltip `3 running Â· 5-hour 41%`. Left-click: open/focus window. Right-click menu:
Open Â· Compact pill Â· Pause notifications (check) Â· Settings Â· Quit. Closing the window hides to tray. `--minimized`
starts in tray only.

**Main window** â€” left `NavigationView`: Overview, Agents, Projects, Today, Settings. Right: detail pane (overlay
`SplitView`/side panel, Acrylic) that opens when any run row is clicked; Esc closes.

- *Overview*
  - Header: `Live Â· updated 12 s ago`; `Stale` pill if `generated_at` > 60 s old; machine indicators `A` `B` with dot
    (online / offline Â· "B offline since 13:02").
  - Summary cards: Running now (count, by tool) Â· Tokens today (Claude / Codex / OpenCode + est. cost) Â·
    5-hour limit (thin ring gauge, tick at 60 % labelled "Codex takes over", "as of 14:12") Â· Weekly limit (ring) Â·
    Top project today. Codex limits shown as a small secondary line on the limit cards.
  - Running now: compact rows â€” tool glyph, title, project, model, machine, elapsed (ticking), live tokens;
    subagents indented under their parent.
  - Finished today: collapsible (Expander), same row template with status dot and duration.
- *Agents*: search box + filters (tool, machine, project, status, model, date range) over the 14-day `runs` table;
  virtualised `ListView`; sort by updated desc.
- *Projects*: per project â€” today and 7-day token totals as thin muted horizontal bars, per-model breakdown; joined with
  the hub's project info from `dashboard-data.json` (`projects[]`: state, next, due, machine) â€” inspect the real file for field names.
- *Today* (replaces the artifact dashboard): from `dashboard-data.json` + `office.json` â€” Due items, Jira issues,
  meeting action items, mail needing a reply, B worker jobs summary, hub `generated` time. Read-only; each item shows
  its link (open in default browser on click is allowed â€” it is a user action, not an app network call).
- *Detail pane*: id (mono, Copy), tool, kind, machine, project, cwd (mono), branch, model(s), effort, entrypoint,
  start / end / duration, token breakdown (input / output / cache read / cache write / reasoning, total, cost estimate),
  tool-call count, parent/child tree (clickable, navigates the pane), task excerpt, report excerpt,
  source file path (mono) with Copy and Open folder (Explorer `/select,`) buttons.
- *Settings*: refresh interval Â· B host name (written to `<data>\config.json` `b_host`) Â· paths (data folder, hub folder) Â·
  prices.json editor (text editor with JSON validation, Save/Revert) Â· theme Â· start with Windows Â· notifications toggles:
  agent finished, agent failed, 5-hour limit crosses 60 %, crosses 85 %, B went offline Â· "Open data folder" Â·
  collector status (heartbeats, last errors) with the command to start it.

**Compact pill**: small always-on-top borderless Acrylic window (`OverlappedPresenter`, IsAlwaysOnTop, no title bar),
shows running count + 5-hour %, draggable, remembers position, click opens main window; toggled from tray.

**Designed states**: first run (no agents.json: shows "No data yet", collector status, the exact command / button
to install the collector task), collector not running (heartbeat > 60 s), B offline, stale data, sqlite missing.

### 5.5 Notifications (AppNotificationManager, unpackaged)

Computed by `NotificationRules` from consecutive snapshots: run running/waiting â†’ done (finished), â†’ failed,
Claude five_hour crossing 60 % and 85 % upward (once per reset window), B online â†’ offline. Each has a Settings
toggle; tray "Pause notifications" suppresses all. No toast for runs older than the app's start time.

## 6. Acceptance tests

Automated:
1. `pytest collector statusline` passes; fixtures are trimmed, anonymised real lines (no prompt text).
2. Claude parser: usage deduped by `message.id`; subagent linked to parent via `toolUseId`; completion status from
   task-notification; incremental re-run with appended lines changes only the delta; truncation resets.
3. Codex parser: cumulative token_count â†’ correct totals and daily deltas; open turn â†’ running; aborted â†’ interrupted.
4. OpenCode parser: against a small fixture sqlite built from anonymised real rows; read-only open.
5. Jobs: running / dead / exit N mapping from fixture meta.json files.
6. Merge: B offline keeps last data stale with `offline_since`; totals combine A+B; atomic write (no partial file read).
7. Steady-state collect pass with no changes < 200 ms on A's real data (measured by `doctor`).
8. `dotnet test app\HqLive.sln` passes (snapshot parsing, formatters, history queries, notification rules).

Manual (Phase 3):
9. App builds and runs unpackaged from `dist\HQLive\HQLive.exe` without admin; tray icon + tooltip work.
10. Screenshots in light and dark match Â§5.3 (Mica Alt visible, Acrylic cards, hairline edges, calm palette, no neon).
11. A dummy Claude subagent and a Codex task appear in Running now within 30 s and move to Finished.
12. B offline (Tailscale down or `ssh worker` blocked) â†’ "B offline since â€¦" within 60 s and a toast.
13. After reboot of A (with Harshit's OK): collector task and app (if Start with Windows on) come back.
14. Zero network calls from the app (verify with Resource Monitor / no HttpClient in code); no AI calls anywhere.
