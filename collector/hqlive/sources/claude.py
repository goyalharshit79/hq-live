import re

from ..models import tokens
from ..source import SourceResult, add_usage, append_run, make_run, track_model, track_time
from ..state import binary_open, json_record
from ..util import excerpt, local_time, pid_alive, read_json

_TYPES = ("assistant", "user", "attachment", "system", "custom-title", "agent-name")
_ACTIVITY_TYPES = ("assistant", "user", "attachment")
_PARSER_VERSION = 3  # Rebuild checkpoints to recover launch timestamps.
_LAUNCH_COMMANDS = (
    ("codex", re.compile(r"\bcodex-companion\b|\bcodex\s+(?:exec|e)\b")),
    ("opencode", re.compile(r"\bopencode\s+run\b")),
)
_JSON_TOKENS = re.compile(rb'"(?:[^"\\]++|\\.)*+"|[\[\]{}:,]')
_TAGS = {
    name: re.compile(r"<" + name + r"\s*>(.*?)</" + name + r"\s*>", re.DOTALL | re.IGNORECASE)
    for name in ("task-id", "status", "result")
}


def _text(content):
    if isinstance(content, str):
        return content
    return next((b.get("text", "") for b in (content or [])
                 if isinstance(b, dict) and b.get("type") == "text"), "")


def _notification(agg, text, stamp):
    values = {name: match[1] for name, pattern in _TAGS.items() if (match := pattern.search(text))}
    agent = values.get("task-id", "").strip().removeprefix("agent-")
    status = values.get("status", "").strip().lower()
    if agent and status in ("completed", "failed", "killed", "error"):
        agg.setdefault("notifications", {})[agent] = [status, excerpt(values.get("result"), 1000), stamp]


def _real_model(value):
    return value if isinstance(value, str) and value and not value.startswith("<") else None


def _assistant(agg, line, message, stamp):
    model = message.get("model")
    track_model(agg, _real_model(model))
    if line.get("effort"):
        agg["effort"] = line["effort"]
    agg["stop"] = message.get("stop_reason")
    agg["permissions"] = False
    agg["error"] = bool(line.get("isApiErrorMessage"))
    amounts = message.get("usage")
    if amounts and stamp:
        seen = agg.setdefault("message_ids", [])
        message_id = message.get("id")
        if message_id not in seen:
            counts = tokens(
                amounts.get("input_tokens", 0), amounts.get("output_tokens", 0),
                amounts.get("cache_read_input_tokens", 0), amounts.get("cache_creation_input_tokens", 0),
                (amounts.get("output_tokens_details") or {}).get("thinking_tokens", 0))
            cache = amounts.get("cache_creation") or {}
            add_usage(agg, stamp, model, counts, cache.get("ephemeral_5m_input_tokens", 0),
                      cache.get("ephemeral_1h_input_tokens", 0))
            if message_id:
                seen.append(message_id)
                del seen[:-500]
    for block in message.get("content") or []:
        kind = block.get("type")
        if kind == "text":
            agg["report"] = excerpt(block.get("text"), 1000)
        elif kind == "tool_use":
            block_id = block.get("id")
            if block_id:
                seen_tools = agg.setdefault("tool_ids", {})
                if block_id in seen_tools:
                    continue
                seen_tools[block_id] = True
            agg["tool_calls"] = agg.get("tool_calls", 0) + 1
            name = block.get("name")
            if block_id and name == "Agent":
                agg.setdefault("agent_tasks", {})[block_id] = excerpt(
                    (block.get("input") or {}).get("prompt"), 500)
            if stamp and name in ("Bash", "PowerShell"):
                command = (block.get("input") or {}).get("command")
                if isinstance(command, str):
                    for tool, pattern in _LAUNCH_COMMANDS:
                        if pattern.search(command):
                            launches = agg.setdefault("launches", [])
                            launches.append([stamp, tool])
                            del launches[:-200]


def _root_type(raw):
    # Skip nested values and stop as soon as the top-level type is known.
    depth = 0
    type_key = False
    type_value = False
    for match in _JSON_TOKENS.finditer(raw):
        symbol = raw[match.start()]
        if symbol in (ord("{"), ord("[")):
            depth += 1
        elif symbol in (ord("}"), ord("]")):
            depth -= 1
        elif depth == 1:
            if symbol == ord('"'):
                if type_value:
                    return json_record(match[0])
                type_key = match.end() - match.start() == 6 and match[0] == b'"type"'
            elif symbol == ord(":"):
                type_value = type_key
            else:
                type_key = type_value = False
    return None


def _parse(agg, raw):
    kind = _root_type(raw)
    if kind is not None and kind not in _TYPES:
        return
    line = json_record(raw)
    kind = line.get("type")
    if kind not in _TYPES:
        return
    stamp = track_time(agg, line.get("timestamp")) if kind in _ACTIVITY_TYPES else None
    for src, dest in (("cwd", "cwd"), ("gitBranch", "branch"), ("entrypoint", "entrypoint")):
        if line.get(src):
            agg[dest] = line[src]
    if kind == "assistant":
        _assistant(agg, line, line.get("message") or {}, stamp)
    elif kind == "user":
        origin = (line.get("origin") or {}).get("kind")
        content = (line.get("message") or {}).get("content")
        if origin == "human" and "task" not in agg:
            task = excerpt(_text(content), 500)
            if task:
                agg["task"] = task
        elif origin == "task-notification":
            _notification(agg, _text(content), stamp)
    elif kind == "attachment":
        attachment = line.get("attachment") or {}
        if attachment.get("type") == "command_permissions":
            agg["permissions"] = True
        elif attachment.get("type") == "queued_command" and attachment.get("commandMode") == "task-notification":
            _notification(agg, _text(attachment.get("prompt")), stamp)
    elif kind == "custom-title":
        agg["title"] = excerpt(line.get("customTitle") or line.get("title"), 120)
    elif kind == "agent-name":
        agg["agent_name"] = excerpt(line.get("agentName") or line.get("name"), 120)


def _live_fields(path):
    data = read_json(path, {})
    fields = ("sessionId", "status", "updatedAt", "cwd", "entrypoint")
    return {key: data[key] for key in fields if key in data}


def _live(ctx):
    sessions = {}
    for path, _ in ctx.files((ctx.config.claude_home / "sessions").glob("*.json")):
        if not path.stem.isdecimal() or not pid_alive(int(path.stem)):
            continue
        try:
            sample = ctx.state.cached(path, _live_fields, {})
            session = sample.get("sessionId")
            if session and sample.get("updatedAt", 0) >= sessions.get(session, {}).get("updatedAt", 0):
                sessions[session] = sample
        except (OSError, ValueError, TypeError, AttributeError) as exc:
            ctx.errors.append(f"claude live: {type(exc).__name__}")
    return sessions


def _meta(path):
    data = read_json(path, {})
    return {"description": excerpt(data.get("description"), 120),
            "agentType": data.get("agentType"), "model": data.get("model"),
            "toolUseId": data.get("toolUseId")}


def _status(ctx, stat, agg, live, notice):
    if notice:
        return ("done" if notice[0] == "completed" else "failed"), notice[0]
    live_status = live.get("status")
    permissions = agg.get("permissions")
    if permissions or live_status == "idle":
        last = agg.get("updated")
        if last and (ctx.now - local_time(last)).total_seconds() < ctx.config.waiting_max_idle_s:
            return "waiting", "permissions" if permissions else "idle"
        return "done", "idle"
    if live_status == "busy":
        return "running", "busy"
    if agg.get("error"):
        return "failed", "error: API"
    if agg.get("stop") == "end_turn":
        return "done", "end_turn"
    if ctx.now.timestamp() - stat.st_mtime < ctx.config.running_window_s:
        return "running", "busy"
    return "done", "idle"


def collect(ctx):
    root = ctx.config.claude_home / "projects"
    if not root.exists():
        return SourceResult()
    result = SourceResult(status="ok")
    live = _live(ctx)
    by_path = {}
    for pattern in ("*/*.jsonl", "*/*/subagents/agent-*.jsonl"):
        for path, stat in ctx.files(root.glob(pattern)):
            try:
                agg = ctx.state.scan(path, stat, "claude", _parse, binary_open,
                                     parser_version=_PARSER_VERSION)
                by_path[path] = _run(ctx, result, path, stat, agg, live, by_path)
            except (OSError, ValueError, TypeError, AttributeError) as exc:
                ctx.errors.append(f"claude file: {type(exc).__name__}")
    for run in result.runs:
        run.children.sort()
    return result


def _run(ctx, result, path, stat, agg, live, by_path):
    parent_id = None
    parent = None
    notice = None
    meta = {}
    session_live = {}
    native = path.stem
    if path.parent.name == "subagents":
        session_dir = path.parent.parent
        session = session_dir.name
        native = f"{session}/{path.stem}"
        parent_path = session_dir.with_suffix(".jsonl")
        parent_id = f"claude:{ctx.config.machine}:{session}"
        parent = by_path.get(parent_path)
        parent_data = ctx.state.runs.get(str(parent_path), {})
        notice = parent_data.get("notifications", {}).get(path.stem.removeprefix("agent-"))
        try:
            meta = ctx.state.cached(path.with_suffix(".meta.json"), _meta, {}, owner=str(path)) or {}
        except (OSError, ValueError, TypeError, AttributeError) as exc:
            ctx.errors.append(f"claude metadata: {type(exc).__name__}")
        if isinstance(meta.get("agentType"), str):
            agg = dict(agg, entrypoint=meta["agentType"])
        task = parent_data.get("agent_tasks", {}).get(meta.get("toolUseId"))
        if task is not None:
            agg = dict(agg, task=task)
        if notice:
            agg = dict(agg, report=notice[1] or agg.get("report", ""))
            if notice[2]:
                agg["updated"] = max(agg.get("updated", notice[2]), notice[2])
        if not agg.get("cwd") and parent:
            agg = dict(agg, cwd=parent.cwd)
    else:
        session_live = live.get(native, {})
        for field in ("cwd", "entrypoint"):
            if not agg.get(field) and session_live.get(field):
                agg = dict(agg, **{field: session_live[field]})
    status, detail = _status(ctx, stat, agg, session_live, notice)
    run = make_run(ctx, path, stat, agg, native, status, detail, parent_id=parent_id,
                   title=meta.get("description") or agg.get("title") or agg.get("agent_name", ""),
                   model_fallback=_real_model(meta.get("model")), ended=notice[2] if notice else None)
    if parent:
        parent.children.append(run.id)
    if agg.get("launches"):
        result.extra.setdefault("launches", {})[run.id] = agg["launches"]
    append_run(ctx, result, run, agg)
    return run
