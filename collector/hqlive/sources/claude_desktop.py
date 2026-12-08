"""Claude desktop app side-session metadata: parent links and result reports.

The app keeps one ``local_<uuid>.json`` per session under
``<claude_desktop_data>/<account>/claude-code-sessions/<org>/<workspace>/``. The files are
large, so only a few small fields are kept and re-read when the file's mtime changes.
"""
from ..util import REPORT_CAP, excerpt, read_json


def _read(path):
    data = read_json(path, {})
    if not isinstance(data, dict):
        return None
    spawned = data.get("spawnedFrom")
    report = data.get("lastTurnReport")
    if isinstance(report, dict):
        report = report.get("report") or report.get("text") or report.get("summary")
    notes = {}
    for note in (data.get("sideSessionNotes") or [])[-10:]:
        if isinstance(note, dict) and note.get("sessionId") and isinstance(note.get("report"), str):
            notes[note["sessionId"]] = excerpt(note["report"], REPORT_CAP)
    return {"local": data.get("sessionId"), "cli": data.get("cliSessionId"),
            "parent": spawned.get("sessionId") if isinstance(spawned, dict) else None,
            "report": excerpt(report, REPORT_CAP), "notes": notes}


def read_sessions(ctx):
    """Return ({local_id: meta}, {child_local_id: report from the parent's sideSessionNotes})."""
    if not ctx.config.source_enabled("claude_desktop"):
        return {}, {}
    sessions = {}
    notes = {}
    pattern = "*/claude-code-sessions/*/*/local_*.json"
    desktop_root = ctx.config.resolved_path("claude_desktop")
    for path, _ in ctx.files(desktop_root.glob(pattern)):
        try:
            meta = ctx.state.cached(path, _read, None, mtime_only=True)
        except (OSError, ValueError, TypeError, AttributeError) as exc:
            ctx.errors.append(f"claude desktop: {type(exc).__name__}")
            continue
        if meta and meta.get("local") and meta.get("cli"):
            sessions[meta["local"]] = meta
            notes.update(meta.get("notes") or {})
    return sessions, notes
