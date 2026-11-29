# HQ Live progress archive

## 2026-11-25 | Phase 1

Completed discovery, project decisions, SPEC.md, and repository initialization. Verified source formats on A and B. Began installing the .NET 10 SDK on A.

## 2026-11-25 | Phase 2 collector

Completed incremental checkpoint fixes, Codex archive isolation, per-window limits, metadata retention, OpenCode, jobs, orchestrator, B usage export, pull and merge, statusline, and Task Scheduler scripts. The first checkpoint migration took 317.7 ms. The final steady pass took 43.2 ms. Live pull recorded B offline. Fixture tests covered stale snapshots, recovery, and combined usage.

## 2026-11-25 | Collector review fixes

Added bounded OpenCode message discovery and deletion reconciliation that preserves daily usage. Pulled snapshots now validate worker identity and shape; failed pulls preserve the cache and appear in A's merged heartbeat. Unique staging and a cross-process publication lock protect concurrent pulls and merges. All 51 tests passed. Two live A passes took 159.7 and 46.8 ms; five passes with message changes on a 588.7 MB synthetic OpenCode database took 17.0 to 17.9 ms each.

## 2026-11-25 | Codex titles and app packaging

Normalized Codex titles from the session index and first prompt, including cached index data. Added user-level app install and uninstall scripts and documented setup and operation in the README. All 59 Python tests passed with a process-local workaround for the missing pytest syntax-highlighting dependency. Both scripts passed PowerShell parser checks without execution.

## 2026-11-26 | Collector parent links

Matched Codex companion jobs to the launch calls in their Claude session and added timing-based links for direct Codex and OpenCode launches. All 63 collector tests passed. After restarting A, the live snapshot linked thread `01a2139e-367a` to “Codex: collector perf on B” and `01a2139e-3f85` to “Codex: UI polish round.” Copied the collector to B, added Claude session metadata to its `orch.py`, and verified a fresh snapshot after restarting B.

## 2026-11-26 | Provider usage and global agent rules

Published and installed the separate Claude and Codex quota cards and read-only Agent Rules page on A. The A collector polls the signed-in Codex account through the local app-server every minute. Claude uses the newest local sample for each window and surfaces its age, source, and reset when available. Verified successive Codex quota refreshes, the remaining percentages in the installed Overview, and the global instructions preview. All 70 Python and 95 .NET tests passed.

## 2026-11-26 | Expire stale Claude quota

Withheld Claude's published quota percentages once a sample is five minutes old or its reported reset passes. Kept the source and capture time visible and verified in tests that a fresh sample restores only its own window. All 71 Python tests passed.

## 2026-11-26 | Keep the latest Claude usage reading

Restored publication of the latest reported Claude usage for each window regardless of sample age. The Overview retains the source, sample age, and last reported label.

## 2026-11-29 | On-demand history and single-instance release candidate

Applied the README and specification updates in the checkout. Built the app changes in `E:\HQ\hqlive-release-20261129` after Windows denied writes to the checkout's app and dist directories. The combined `hqlive-app.patch` passes Git's apply check against the checkout. Release build, 97 xUnit tests, and 73 pytest tests passed. The isolated publish includes both icon assets. A second launch exited successfully and showed the original hidden window. After 20 seconds on Overview, the sole candidate process used 185.0 MiB private memory and 257.3 MiB working set. The sandbox desktop did not expose foreground focus. Windows denied writes to the installed app directory.
