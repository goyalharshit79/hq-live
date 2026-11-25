# HQ Live — STATUS

## State
Feature-complete on branch `feat/v1` (not merged to main yet).
- Collectors unattended on A and B (tasks HQLive-Collector-A/B); A pulls B every 30 s -> agents.json. Steady pass A ~145 ms, B ~160 ms.
- App installed to %LOCALAPPDATA%\Programs\HQLive with Start menu shortcut "HQ Live". Liquid-glass design + live Canvas.
- Verified: subagent visible in 13 s and moves to finished; Codex tasks live; B offline shown within seconds and toast delivered; agent-finished toasts; 34 clean launches.
- statusLine writes limits.json; brief skill + weekday task use E:\HQ and no longer publish the artifact.
- Tests: collector 60 pytest, app 73 xUnit.

## Next
- Ask Harshit: merge feat/v1 -> main; reboot test (collectors + app come back); turn on "Start with Windows" in Settings if wanted.
- Polish nits: canvas "Show finished" checkbox uses system blue not slate accent; edges can cross a parent's label.
- Not checked by eye: tray icon badge/tooltip/menu and compact pill (Do Not Disturb hid toast banners).

## Due
None set.

## Blockers
None. Claude limits refresh only while a Claude Code CLI session renders the status line (desktop sessions do not).

## Decisions
Replaces the Work HQ artifact dashboard. .NET 10. Compact pill yes. Collector 15 s, pull 30 s, 14-day history. Liquid-glass design with Win2D; refraction as a masked lens-edge band (DisplacementMap unsupported by the compositor).

## Last session
2026-11-25: built, reviewed, redesigned, canvas added, installed. History in docs/PROGRESS_ARCHIVE.md.
