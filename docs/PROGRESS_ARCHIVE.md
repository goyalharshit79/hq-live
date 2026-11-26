# HQ Live progress archive

## 2026-11-25 | Phase 1

Completed discovery, project decisions, SPEC.md, and repository initialization. Verified source formats on A and B. Began installing the .NET 10 SDK on A.

## 2026-11-25 | Phase 2 collector

Completed incremental checkpoint fixes, Codex archive isolation, per-window limits, metadata retention, OpenCode, jobs, orchestrator, B usage export, pull and merge, statusline, and Task Scheduler scripts. The first checkpoint migration took 317.7 ms. The final steady pass took 43.2 ms. Live pull recorded B offline. Fixture tests covered stale snapshots, recovery, and combined usage.

## 2026-11-25 | Collector review fixes

Added bounded OpenCode message discovery and deletion reconciliation that preserves daily usage. Pulled snapshots now validate worker identity and shape; failed pulls preserve the cache and appear in A's merged heartbeat. Unique staging and a cross-process publication lock protect concurrent pulls and merges. All 51 tests passed. Two live A passes took 159.7 and 46.8 ms; five passes with message changes on a 588.7 MB synthetic OpenCode database took 17.0 to 17.9 ms each.

## 2026-11-25 | Codex titles and app packaging

Normalized Codex titles from the session index and first prompt, including cached index data. Added user-level app install and uninstall scripts and documented setup and operation in the README. All 59 Python tests passed with a process-local workaround for the missing pytest syntax-highlighting dependency. Both scripts passed PowerShell parser checks without execution.
