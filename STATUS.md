# HQ Live STATUS

## State
Phase 2 collector, pull and merge, statusline, and task scripts are implemented on `feat/collector-core`. The four collector review fixes are complete.

## Next
- Commit the collector changes after review, then fill in `prices.json`.
- Verify live B collection and Task Scheduler registration during deployment.

## Due
None set.

## Blockers
Windows denied access to Claude Desktop history on A. The live scp attempt failed, and A published B offline.

## Decisions
HQ Live replaces the Work HQ artifact dashboard in Phase 4. .NET 10, compact pill, 15 s collection, 30 s pull, and 14-day history.

## Last session
2026-11-25. Fixed OpenCode message-only updates and deletion reconciliation, worker snapshot validation, and cross-process publication. All 51 collector/statusline tests passed. Live A `pass_ms`: 159.7 and 46.8; a 588.7 MB synthetic OpenCode DB took 17.0 to 17.9 ms per changed steady pass.
