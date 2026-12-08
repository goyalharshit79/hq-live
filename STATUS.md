# HQ Live - STATUS

## State
v1 merged to `main` (2026-11-26); feat/v1 kept.
- Collectors unattended on A and B (tasks HQLive-Collector-A/B); A pulls B every 30 s -> agents.json. Steady pass A ~145 ms, B ~160 ms.
- App installed to %LOCALAPPDATA%\Programs\HQLive with Start menu shortcut "HQ Live". Liquid-glass design + live Canvas.
- Verified: subagent visible in 13 s and moves to finished; Codex tasks live; B offline shown within seconds and toast delivered; agent-finished toasts; 34 clean launches.
- statusLine writes limits.json; brief skill + weekday task use E:\HQ and no longer publish the artifact.
- Tests: 71 pytest, 95 xUnit.
- 2026-11-26: freeze-and-close crash fixed (Win2D "same factory" COMException; one device per compositor, capped lens retries, serialized crash log). Merged to main; 3x stress runs survived. Crash log: %LOCALAPPDATA%\HQLive\logs\app.log.

## Next
- Reboot test passed 2026-11-26 10:50 (collector task back, fresh snapshot, B pulled). Check: powershell -ExecutionPolicy Bypass -File scripts\check-after-reboot.ps1. "Start with Windows" is off (user's choice).
- Canvas revision 2 shipped (tool glyph/tint, legend, capsule toolbar, calmer motion); dark glass outline fixed.
- Not checked by eye: tray icon badge/tooltip/menu and compact pill (Do Not Disturb hid toast banners).

- 2026-11-26: Agent Rules tab now serves rules-summary.json (written by collector thread `rules_summary` via codex when global rules/config files change; force: `python -m hqlive rules`). Restart HQLive-Collector-A to load it.

## Due
None set.

## Blockers
None. Claude quota now comes from the account usage endpoint (claude-usage.json, polled every 60 s by the collector).

## Decisions
Replaces the Work HQ artifact dashboard. .NET 10. Compact pill yes. Collector 15 s, pull 30 s, 14-day history. Liquid-glass design with Win2D; refraction as a masked lens-edge band (DisplacementMap unsupported by the compositor).

## Last session
2026-12-08: collector now captures briefs/reports across sessions: desktop side sessions linked to parent via Claude-Data `local_*.json` (`spawnedFrom`, start_session prompt as brief, `lastTurnReport`/`sideSessionNotes`), SendMessage follow-ups appended to task excerpt, Codex-from-Claude prompts, OpenCode task/report; caps 2000. A collector restarted and verified. Uncommitted. TODO: B collector needs the code (pull after commit); cross-machine links (side session on B) not mapped; reinstall app for CanvasTree cap. 72 pytest, 112 xUnit.
2026-12-07 (`oc/recall-tab`): added read-only Recall sidebar page, core summary/CSV readers, debounced file watching, config keys, and xUnit tests (unbuilt on B; verify `dotnet build` & `dotnet test` on A).
2026-11-30: installed HQ Live on B (worker) at %LOCALAPPDATA%\Programs\HQLive, settings DataFolder D:\HQ\live; app falls back to agents-B.json when no merged snapshot (B shows B only, A offline). Uncommitted (FileReaders.cs, LiveViewModel.cs). Build in dist\HQLive-B.
2026-11-29: installed icon + on-demand history + single-instance guard (7 stale copies -> 1). Profiled: managed heap ~14 MB, rest is glass blur on the AMD iGPU. Shared GlassPane effect factories and page teardown while hidden: open 315 MB with spikes to 510 -> flat ~248 MB. Hiding to tray does not lower it further (native memory retained). All uncommitted; 97 xUnit, 73 pytest pass. Not checked: toasts/pill while hidden, minimize/restore from taskbar.
2026-11-27: icon and on-demand patches built in writable copies (writes to app/dist were denied then).
2026-11-26: restored the last reported Claude percentage per window. The Overview shows the source and age of older readings. History in docs/PROGRESS_ARCHIVE.md.
