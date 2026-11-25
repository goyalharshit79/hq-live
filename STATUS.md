# HQ Live STATUS

## State
Phase 1 spec is complete. Phase 2 collector core and Claude/Codex sources are implemented on `feat/collector-core`.

## Next
- Review and commit the collector changes, then fill in `prices.json`.
- Continue the WinUI test build and the remaining OpenCode, jobs, orchestrator, pull/merge, statusline, and task-script work.

## Due
None set.

## Blockers
Claude Desktop limits could not be verified against the live history file on A because Windows denied directory access.

## Decisions
HQ Live replaces the Work HQ artifact dashboard in Phase 4. .NET 10, compact pill, 15 s collection, 30 s pull, and 14-day history.

## Last session
2026-11-25. Collector tests passed (11). Machine A collected 119 Claude and 65 Codex runs with zero JSONL parse errors. The unchanged pass took 71.1 ms.
