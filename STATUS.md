# HQ Live - STATUS

## State
v1 merged to `main` (2026-11-26); feat/v1 kept.
- Collectors unattended on A and B (tasks HQLive-Collector-A/B); A pulls B every 30 s -> agents.json. Steady pass A ~145 ms, B ~160 ms.
- App installed to %LOCALAPPDATA%\Programs\HQLive with Start menu shortcut "HQ Live". Liquid-glass design + live Canvas.
- Verified: subagent visible in 13 s and moves to finished; Codex tasks live; B offline shown within seconds and toast delivered; agent-finished toasts; 34 clean launches.
- statusLine writes limits.json; brief skill + weekday task use E:\HQ and no longer publish the artifact.
- Tests: collector 60 pytest, app 94 xUnit.
- 2026-11-26: freeze-and-close crash fixed (Win2D "same factory" COMException; one device per compositor, capped lens retries, serialized crash log). Merged to main; 3x stress runs survived. Crash log: %LOCALAPPDATA%\HQLive\logs\app.log.

## Next
- Reboot test passed 2026-11-26 10:50 (collector task back, fresh snapshot, B pulled). Check: powershell -ExecutionPolicy Bypass -File scripts\check-after-reboot.ps1. "Start with Windows" is off (user's choice).
- Canvas revision 2 shipped (tool glyph/tint, legend, capsule toolbar, calmer motion); dark glass outline fixed.
- Not checked by eye: tray icon badge/tooltip/menu and compact pill (Do Not Disturb hid toast banners).

## Due
None set.

## Blockers
None. Claude limits refresh only while a Claude Code CLI session renders the status line (desktop sessions do not).

## Decisions
Replaces the Work HQ artifact dashboard. .NET 10. Compact pill yes. Collector 15 s, pull 30 s, 14-day history. Liquid-glass design with Win2D; refraction as a masked lens-edge band (DisplacementMap unsupported by the compositor).

## Last session
2026-11-25: built, reviewed, redesigned, canvas added, installed. History in docs/PROGRESS_ARCHIVE.md.
