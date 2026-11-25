# HQ Live — STATUS

## State
Phase 1 (spec) done: SPEC.md written. Toolchain: .NET 10 SDK being installed on A.
Discovery verified source formats on A and B (Claude, Codex, OpenCode sqlite, worker-jobs meta.json).

## Next
- Test-build an empty WinUI 3 app with `dotnet build` (no VS Build Tools).
- Phase 2 via Codex: collector core + Claude/Codex parsers; WinUI app (parallel); then OpenCode/jobs/orch, pull/merge, statusLine, task scripts.

## Due
None set.

## Blockers
None.

## Decisions
Replaces the Work HQ artifact dashboard (brief stops publishing in Phase 4). .NET 10, compact pill yes, 15 s / 30 s cadence, 14-day history, limits from new statusLine + desktop file.

## Last session
2026-11-25: discovery, decisions, SPEC.md, repo init.
