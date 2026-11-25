
import json
import re
import sqlite3
from collections import defaultdict
from contextlib import closing
from itertools import chain

from ..models import TOKEN_FIELDS, UsageRow, tokens
from ..source import SourceResult, make_run
from ..state import signature
from ..util import iso_local

_JOB = re.compile(r"^([A-Za-z0-9_-]{1,64}) \| ")
_OVERLAP_MS = 15 * 60 * 1000
_RECENT_ROWIDS = 4096
_CACHE_VERSION = 1
_SESSION_FIELDS = ("id", "parent_id", "directory", "title", "model", "time_created", "time_updated")


def _message(row, cutoff):
    data = json.loads(row["data"])
    if data.get("role", row.get("type")) != "assistant":
        return None
    time = data.get("time") or {}
    created = time.get("created") or row["time_created"]
    if created < cutoff:
        return None
    usage = data.get("tokens") or {}
    cache = usage.get("cache") or {}
    return {
        "created": created, "completed": time.get("completed"),
        "error": (data.get("error") or {}).get("name"),
        "model": data.get("modelID"), "provider": data.get("providerID"),
        "cost": data.get("cost"),
        "tokens": tokens(usage.get("input") or 0, usage.get("output") or 0,
                         cache.get("read") or 0, cache.get("write") or 0,
                         usage.get("reasoning") or 0),
    }


def _index_on(db, table, column):
    for row in db.execute(f"PRAGMA index_list({table})"):
        if not row["partial"]:
            first = db.execute("SELECT name FROM pragma_index_info(?) ORDER BY seqno LIMIT 1",
                               (row["name"],)).fetchone()
            if first and first[0] == column:
                return True
    return False


def _by_ids(db, table, projection, ids):
    ids = list(ids)
    for start in range(0, len(ids), 500):
        batch = ids[start:start + 500]
        placeholders = ','.join('?' for _ in batch)
        yield from db.execute(f"SELECT {projection} FROM {table} WHERE id IN ({placeholders})", batch)


def _latest_id(cached):
    return max(cached, key=lambda msg_id: (cached[msg_id]["created"], msg_id))


def _harvest(db, previous, cutoff):
    fields = {row["name"] for row in db.execute("PRAGMA table_info(message)")}
    sessions, messages = "session", "message"
    if not fields:
        sessions, messages = "session_v2", "session_message"
        fields = {row["name"] for row in db.execute("PRAGMA table_info(session_message)")}
    if not fields:
        raise ValueError("OpenCode message table missing")
    session_columns = {row["name"] for row in db.execute(f"PRAGMA table_info({sessions})")}
    projection = ", ".join(key if key in session_columns else f"NULL AS {key}"
                           for key in _SESSION_FIELDS)
    has_parts = bool(db.execute("PRAGMA table_info(part)").fetchone())
    updated = "time_updated" if "time_updated" in fields else "time_created"
    updated_index = _index_on(db, messages, updated)
    projection_msg = f"id, session_id, time_created, {updated} AS changed, data"
    if "type" in fields:
        projection_msg += ", type"

    old_sessions = previous.get("sessions", {})
    watermark = previous.get("watermark", 0)
    lower = max(cutoff, watermark - _OVERLAP_MS)
    session_rows = db.execute(f"SELECT {projection} FROM {sessions} WHERE time_updated >= ?", (cutoff,))
    current = {}
    candidates = set()
    for row in session_rows:
        session = dict(row)
        key = session["id"]
        old = old_sessions.get(key, {})
        current[key] = dict(session, messages=dict(old.get("messages", {})),
                            deleted_usage=dict(old.get("deleted_usage", {})),
                            tool_calls=old.get("tool_calls", 0))
        if (not old or session["time_updated"] != old["time_updated"]
                or session["time_updated"] >= lower or previous.get("version") != _CACHE_VERSION):
            candidates.add(key)

    def consume(rows):
        nonlocal watermark
        for row in rows:
            row = dict(row)
            key = row["session_id"]
            watermark = max(watermark, row["changed"] or 0)
            if key in current:
                candidates.add(key)
                cached = current[key]["messages"]
                item = _message(row, cutoff)
                if item is None:
                    cached.pop(row["id"], None)
                else:
                    cached[row["id"]] = item
                    current[key]["deleted_usage"].pop(row["id"], None)

    if updated_index:
        consume(db.execute(f"SELECT {projection_msg} FROM {messages} WHERE {updated} >= ?", (lower,)))
    else:
        if _index_on(db, messages, "time_created"):
            window, bound = "time_created >= ?", lower
        else:
            window, bound = f"rowid > (SELECT max(rowid) FROM {messages}) - ?", _RECENT_ROWIDS
        consume(db.execute(f"SELECT {projection_msg} FROM {messages} WHERE {window} AND {updated} >= ?",
                           (bound, lower)))

    latest = {_latest_id(session["messages"]): key for key, session in current.items()
              if key not in candidates and session["messages"]}
    for row in _by_ids(db, messages, f"id, session_id, {updated} AS changed", latest):
        key = latest.get(row["id"])
        if key == row["session_id"]:
            del latest[row["id"]]
            if not updated_index and (row["changed"] or 0) >= lower:
                candidates.add(key)
    candidates.update(latest.values())

    for key in sorted(candidates):
        if not updated_index or key not in old_sessions:
            since = lower if key in old_sessions else cutoff
            consume(db.execute(f"""
                SELECT {projection_msg} FROM {messages}
                WHERE session_id = ? AND {updated} >= ?
            """, (key, since)))
    cached_ids = {msg_id: key for key in candidates for msg_id in current[key]["messages"]}
    for row in _by_ids(db, messages, "id, session_id", cached_ids):
        if cached_ids.get(row["id"]) == row["session_id"]:
            del cached_ids[row["id"]]
    for msg_id, key in cached_ids.items():
        session = current[key]
        session["deleted_usage"][msg_id] = session["messages"].pop(msg_id)

    if has_parts:
        for key in candidates:
            current[key]["tool_calls"] = db.execute("""
                SELECT COUNT(*) FROM part
                WHERE session_id = ? AND json_valid(data) AND json_extract(data, '$.type') = 'tool'
            """, (key,)).fetchone()[0]
    return {"sessions": current, "watermark": watermark, "version": _CACHE_VERSION}


def _emit(ctx, path, stat, result, state, cutoff):
    machine = ctx.config.machine
    for key, session in state["sessions"].items():
        if session["time_updated"] < cutoff:
            continue
        messages = sorted(((item["created"], msg_id, item)
                           for msg_id, item in session["messages"].items()))
        model_data = json.loads(session["model"]) if session["model"] else {}
        model = (model_data or {}).get("id")
        latest = messages[-1][2] if messages else {}
        status, detail = "done", "end_turn"
        if latest.get("error"):
            status, detail = "failed", f"error: {latest['error']}"
        elif (latest and not latest["completed"]
              and ctx.now.timestamp() * 1000 - session["time_updated"] < ctx.config.running_window_s * 1000):
            status, detail = "running", "busy"
        title = session["title"] or ""
        parent = session["parent_id"]
        parent_id = f"opencode:{machine}:{parent}" if parent else None
        job = _JOB.match(title)
        if job:
            name = job[1]
            tool = "orchestrator" if name.startswith("orch-") else "job"
            parent_id = f"{tool}:{machine}:{name}"
        agg = {"tool": "opencode", "cwd": session["directory"] or "", "entrypoint": "opencode",
               "model": latest.get("model") or model, "effort": (model_data or {}).get("variant"),
               "started": iso_local(session["time_created"]), "updated": iso_local(session["time_updated"]),
               "tool_calls": session["tool_calls"]}
        run = make_run(ctx, path, stat, agg, key, status, detail, title=title, parent_id=parent_id,
                       ended=iso_local(latest["completed"]) if latest.get("completed") else None)
        run.kind = "subagent" if parent else "session"
        daily = defaultdict(lambda: [tokens(), None])
        for _, _, item in messages:
            model_id = item["model"] or model or ""
            if model_id and model_id not in run.models:
                run.models.append(model_id)
            if item["cost"] is not None:
                run.cost_usd = (run.cost_usd or 0) + item["cost"]
                run.cost_source = "source"
            for field in TOKEN_FIELDS:
                run.tokens[field] += item["tokens"][field]
        all_usage = chain((item for _, _, item in messages), session["deleted_usage"].values())
        for item in all_usage:
            created = item["created"]
            if created >= cutoff:
                model_id = item["model"] or model or ""
                day = iso_local(created)[:10]
                bucket = daily[day, model_id]
                for field in TOKEN_FIELDS:
                    bucket[0][field] += item["tokens"][field]
                if item["cost"] is not None:
                    bucket[1] = (bucket[1] or 0) + item["cost"]
        for (day, model_id), (amounts, cost) in daily.items():
            result.usage_daily.append(UsageRow(
                run.id, day, model_id, run.tool, machine, run.project, **amounts, cost_usd=cost))
        result.runs.append(run)


def collect(ctx):
    path = ctx.config.opencode_db
    try:
        stat = path.stat()
    except FileNotFoundError:
        if ctx.state.opencode:
            ctx.state.opencode = {}
            ctx.state.dirty = True
        return SourceResult()
    marks = [signature(stat), None]
    try:
        marks[1] = signature(path.with_name(path.name + "-wal").stat())
    except FileNotFoundError:
        pass
    prior = ctx.state.opencode
    cutoff = int(ctx.cutoff.replace(hour=0, minute=0, second=0, microsecond=0).timestamp() * 1000)
    session_cutoff = int(ctx.cutoff.timestamp() * 1000)
    same_file = (prior.get("path") == str(path)
                 and prior["marks"][0]["inode_hint"] == marks[0]["inode_hint"])
    current = prior if same_file else {}
    if current.get("marks") != marks or current.get("version") != _CACHE_VERSION:
        with closing(sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True, timeout=2)) as db:
            db.row_factory = sqlite3.Row
            db.execute("BEGIN")
            current = _harvest(db, current, cutoff)
        current.update(path=str(path), marks=marks)
    sessions = current["sessions"]
    retained = {}
    for key, session in sessions.items():
        if session["time_updated"] >= session_cutoff:
            for field in ("messages", "deleted_usage"):
                messages = session[field]
                if any(item["created"] < cutoff for item in messages.values()):
                    session = dict(session, **{field: {msg_id: item for msg_id, item in messages.items()
                                                      if item["created"] >= cutoff}})
            retained[key] = session
    if retained != sessions:
        current = dict(current, sessions=retained)
    result = SourceResult(status="ok")
    _emit(ctx, path, stat, result, current, cutoff)
    if current is not prior:
        ctx.state.opencode = current
        ctx.state.dirty = True
    return result
