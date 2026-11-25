# HQ Live — STATUS

## State
Working end to end on branch `feat/v1` (not merged to main yet).
- Collector runs unattended on A (task HQLive-Collector-A) and B (HQLive-Collector-B); A pulls B every 30 s and writes agents.json.
- statusLine added to ~/.claude/settings.json (writes limits.json). prices.json filled (estimates).
- WinUI 3 app (.NET 10, Windows App SDK 2.7) published to dist\HQLive; reviewed in light and dark.
- Tests: collector 51 pytest, app 21 xUnit, all passing.

## Next
- Codex rounds in flight: UI polish (cards row, detail pane grid, title bar buttons, settings rows) and B collector speed (steady pass ~650 ms on B, target < 200 ms).
- Then: dummy Claude subagent + Codex task visible within 30 s; B offline test + toast; tray/pill/toast checks; reboot test (ask first).
- Phase 4: README, Start menu shortcut, retire the artifact publish step in the brief skill, merge to main.

## Due
None set.

## Blockers
None. (Desktop-file "permission denied" only happens inside the Codex sandbox; the real collector reads it.)

## Decisions
Replaces the Work HQ artifact dashboard. .NET 10 (8 is out of support). Compact pill yes. Collector 15 s, pull 30 s, 14-day history. Limits: statusLine + desktop file, newest per window.

## Last session
2026-11-25: discovery, spec, collector + app built by Codex and reviewed, tasks installed on A and B.
Codex agents must not update STATUS.md; history goes to docs/PROGRESS_ARCHIVE.md.
