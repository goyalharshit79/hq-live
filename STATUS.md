# HQ Live — STATUS

## State
Working end to end on branch `feat/v1` (not merged to main yet).
- Collectors run unattended on A and B (tasks HQLive-Collector-A/B); A pulls B every 30 s -> agents.json. Steady pass: A ~145 ms, B ~160 ms.
- statusLine in ~/.claude/settings.json writes limits.json. prices.json filled (estimates).
- App: liquid-glass redesign (docs/DESIGN.md) + live Canvas page (bubbles per agent, parent/child edges, handoff view).
- Verified: subagent visible in 13 s and moves to finished; Codex tasks visible live; B online/merge; old idle sessions no longer "waiting".
- brief skill + weekday task now use E:\HQ and no longer publish the claude.ai artifact.
- Tests: collector 59 pytest, app 68 xUnit.

## Next
- Codex round in flight: canvas overlap/edge trimming, startup crash (0xc000027b, intermittent) + crash log, ignore `<synthetic>` model.
- Then: screenshots light/dark, commit, redeploy B, install app (scripts\install-app.ps1) + Start menu, B-offline toast test, tray/pill/toast check.
- Ask Harshit: reboot test; merge feat/v1 -> main.

## Due
None set.

## Blockers
None. Claude limits only refresh while a CLI session renders the status line (desktop sessions don't).

## Decisions
Replaces the Work HQ artifact dashboard. .NET 10. Compact pill yes. Collector 15 s, pull 30 s, 14-day history. Liquid-glass design with Win2D; refraction done as a masked lens-edge band (DisplacementMap unsupported by the compositor).

## Last session
2026-11-25: built, reviewed and redesigned; canvas added. History in docs/PROGRESS_ARCHIVE.md.
