# HQ Live STATUS

## State
Phase 2 collector, pull and merge, statusline, and task scripts are implemented on `feat/collector-core`.

## Next
- Review and commit the collector changes, then fill in `prices.json`.
- Verify live B collection and Task Scheduler registration during deployment.

## Due
None set.

## Blockers
Windows denied access to Claude Desktop history on A. The live scp attempt failed, and A published B offline.

## Decisions
HQ Live replaces the Work HQ artifact dashboard in Phase 4. .NET 10, compact pill, 15 s collection, 30 s pull, and 14-day history.

## Last session
2026-11-25. Collector and statusline tests passed (31). Final A pass times were 198.8 ms and 43.2 ms, including OpenCode. Pull persisted B offline and wrote the merged snapshot. All four PowerShell scripts passed syntax checks.
