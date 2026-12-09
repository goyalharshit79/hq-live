import os
import re
from logging import getLogger

from ..config import CODEX_ROLLOUT_ID, session_files, zstd
from ..logsetup import log_exception
from ..models import TOKEN_FIELDS, tokens
from ..source import SourceResult, add_usage, append_run, make_run, track_model, track_time
from ..state import binary_open, json_record
from ..util import REPORT_CAP, TASK_CAP, excerpt, iso_local, local_time, read_json

_CALLS = ("function_call", "custom_tool_call", "local_shell_call")
_COMPANION_PREFIX = "Codex Companion Task:"
_TASK_WRAPPER = re.compile(r"^\s*<task>|</task>\s*$")
_PARSER_VERSION = 2  # Rebuild aggregates to capture item_completed user messages.
_JOBS_VERSION = 2  # Cached job tuples include the prompt excerpt.


def _title(value, limit):
    if not isinstance(value, str):
        return ""
    return excerpt(value.strip().removeprefix(_COMPANION_PREFIX).strip(), limit)


def _usage(agg, payload, stamp):
    limits = payload.get("rate_limits") or {}
    windows = {}
    if limits.get("limit_id") in (None, "codex"):
        for name, minutes in (("primary", 300), ("secondary", 10080)):
            sample = limits.get(name) or {}
            used = sample.get("used_percent")
            if sample.get("window_minutes") == minutes and type(used) in (int, float) and 0 <= used <= 100:
                reset = sample.get("resets_at")
                windows[name] = dict(used_pct=used, window_minutes=minutes,
                                     resets_at=iso_local(reset) if reset is not None else None)
    if windows and stamp and stamp >= agg.get("limits", {}).get("as_of", ""):
        agg["limits"] = dict(windows, as_of=stamp)
    fields = (payload.get("info") or {}).get("total_token_usage")
    if fields is None or not stamp:
        return
    cached = fields.get("cached_input_tokens", 0)
    current = tokens(fields.get("input_tokens", 0) - cached, fields.get("output_tokens", 0),
                     cached, fields.get("cache_write_input_tokens", 0),
                     fields.get("reasoning_output_tokens", 0))
    previous = agg.get("cumulative") or tokens()
    delta = {key: current[key] - previous[key] for key in TOKEN_FIELDS}
    if any(delta.values()):
        add_usage(agg, stamp, agg.get("model"), delta)
    agg["cumulative"] = current


def _item_text(item):
    return "\n".join(part["text"] for part in item.get("content") or []
                     if isinstance(part, dict) and isinstance(part.get("text"), str))


def _event(agg, payload, stamp):
    event = payload.get("type")
    if event == "token_count":
        _usage(agg, payload, stamp)
    elif event == "user_message" and "task" not in agg:
        task = excerpt(payload.get("message"), TASK_CAP)
        if task:
            agg["task"] = task
    elif event == "item_completed" and "task" not in agg:
        item = payload.get("item") or {}
        if item.get("type") == "UserMessage":
            task = excerpt(_item_text(item), TASK_CAP)
            if task:
                agg["task"] = task
    elif event == "task_started":
        turn = payload.get("turn_id")
        opened = agg.setdefault("open_turns", [])
        if turn not in opened:
            opened.append(turn)
        agg["turn_status"] = "busy"
    elif event in ("task_complete", "turn_aborted"):
        opened = agg.setdefault("open_turns", [])
        turn = payload.get("turn_id") or (opened[-1] if opened else None)
        if turn in opened:
            opened.remove(turn)
        if event == "task_complete":
            agg["turn_status"] = "end_turn"
            if isinstance(payload.get("last_agent_message"), str):
                agg["report"] = excerpt(payload["last_agent_message"], REPORT_CAP)
        else:
            reason = payload.get("reason")
            agg["turn_status"] = ("error" if isinstance(reason, str)
                                  and re.search(r"error|fail", reason, re.IGNORECASE)
                                  else "interrupted")
        if stamp:
            agg["turn_ended"] = stamp


def _parse(agg, raw):
    record = json_record(raw)
    kind = record.get("type")
    stamp = track_time(agg, record.get("timestamp"))
    payload = record.get("payload") or {}
    if kind == "session_meta":
        model = ((payload.get("base_instructions") or {}).get("provenance") or {}).get("model")
        if not agg.get("model") and isinstance(model, str):
            track_model(agg, model)
        for key, value in (("id", payload.get("id")), ("cwd", payload.get("cwd")),
                           ("entrypoint", payload.get("originator")),
                           ("branch", (payload.get("git") or {}).get("branch"))):
            if value:
                agg[key] = value
    elif kind == "turn_context":
        track_model(agg, payload.get("model"))
        for key in ("effort", "cwd"):
            if payload.get(key):
                agg[key] = payload[key]
    elif kind == "event_msg":
        _event(agg, payload, stamp)
    elif kind == "response_item" and payload.get("type") in _CALLS:
        agg["tool_calls"] = agg.get("tool_calls", 0) + 1


def _index(agg, raw):
    row = json_record(raw)
    if row.get("id") and row.get("thread_name"):
        agg.setdefault("names", {})[row["id"]] = _title(row["thread_name"], 120)


def _companion_job(path):
    try:
        data = read_json(path, {})
    except ValueError:
        return None
    if not isinstance(data, dict):
        return None
    thread, session = data.get("threadId"), data.get("sessionId")
    if not all(isinstance(value, str) and value for value in (thread, session)):
        return None
    try:
        created = data.get("createdAt")
        created = local_time(created).timestamp() if created is not None else None
    except (ValueError, TypeError, OverflowError, OSError):
        created = None
    prompt = (data.get("request") or {}).get("prompt")
    task = _TASK_WRAPPER.sub("", prompt).strip() if isinstance(prompt, str) else ""
    return thread, session, created, excerpt(task, TASK_CAP)


def _companion_jobs(ctx):
    if not ctx.config.source_enabled("claude"):
        return {}
    root = ctx.config.resolved_path("claude") / "plugins" / "data" / "codex-openai-codex" / "state"
    launches = {}
    for path in root.glob("*/jobs/task-*.json"):
        try:
            job = ctx.state.cached(path, _companion_job, mtime_only=True, cache_version=_JOBS_VERSION)
        except OSError:
            continue
        if job:
            thread, session, created, task = job
            previous = launches.get(thread)
            # A resume can produce another job for the same thread. Use its original launch.
            if previous is None or (created is not None and (previous[1] is None or created < previous[1])):
                launches[thread] = session, created, task
    return launches


def collect(ctx):
    if not ctx.config.source_enabled("codex"):
        return SourceResult(status="disabled")
    home = ctx.config.resolved_path("codex")
    try:
        with os.scandir(home):
            pass
    except FileNotFoundError:
        return SourceResult()
    result = SourceResult(status="ok", extra={"skipped_zst": 0, "damaged_zst": 0, "parse_errors": 0})
    zstd_errors = (EOFError, getattr(zstd, "ZstdError", EOFError))
    damaged_archives = ctx.state.codex_archive_errors
    ctx.state.codex_archive_errors = {}
    names = {}
    index = home / "session_index.jsonl"
    try:
        parsed = ctx.state.scan(index, index.stat(), "codex-index", _index, binary_open,
                                parser_version=1)
        names = parsed.get("names", {})
        result.extra["parse_errors"] = parsed["parse_errors"]
    except FileNotFoundError:
        pass
    except (OSError, ValueError, TypeError) as exc:
        ctx.errors.append(f"codex index: {type(exc).__name__}")
    launches = _companion_jobs(ctx)
    latest = None
    seen = set()
    for path, stat in ctx.files(session_files(home, "codex"), include_old=True):
        compressed = path.name.endswith(".jsonl.zst")
        if compressed and zstd is None:
            result.extra["skipped_zst"] += 1
            continue
        if (not compressed and path.suffix != ".jsonl") or stat.st_mtime < ctx.cutoff.timestamp():
            continue
        if compressed:
            mark = (stat.st_size, stat.st_mtime_ns)
            cached_error = damaged_archives.get(path)
            if cached_error and cached_error[0] == mark:
                ctx.state.codex_archive_errors[path] = cached_error
                ctx.errors.append(f"codex file: {cached_error[1]}")
                result.extra["damaged_zst"] += 1
                continue
        try:
            agg = ctx.state.scan(path, stat, "codex", _parse,
                                    zstd.open if compressed else binary_open, compressed=compressed,
                                 parser_version=_PARSER_VERSION)
            native = agg.get("id")
            if not native:
                match = CODEX_ROLLOUT_ID.search(path.name.removesuffix(".zst").removesuffix(".jsonl"))
                native = match[0] if match else path.name.removesuffix(".zst").removesuffix(".jsonl")
            if native in seen:
                continue
            seen.add(native)
            detail = agg.get("turn_status", "idle")
            status = "done"
            if agg.get("open_turns"):
                if ctx.now.timestamp() - stat.st_mtime < ctx.config.running_window_s:
                    status, detail = "running", "busy"
                else:
                    detail = "idle"
            elif detail == "error":
                status = "failed"
            title = names.get(native) or _title(agg.get("task"), 80) or excerpt(native, 120)
            session, created, job_task = launches.get(native, (None, None, ""))
            if job_task and not agg.get("task"):
                agg = dict(agg, task=job_task)
            run = make_run(ctx, path, stat, agg, native, status, detail, title=title,
                           parent_id=f"claude:{ctx.config.machine}:{session}" if session else None,
                           ended=agg.get("turn_ended") if not agg.get("open_turns") else None)
            if created is not None:
                result.extra.setdefault("launch_times", {})[run.id] = created
            append_run(ctx, result, run, agg)
            sample = agg.get("limits")
            if sample and (latest is None or local_time(sample["as_of"]) > local_time(latest["as_of"])):
                latest = sample
        except (OSError, ValueError, TypeError, AttributeError, *zstd_errors) as exc:
            ctx.errors.append(f"codex file: {type(exc).__name__}")
            if compressed and isinstance(exc, (*zstd_errors, OSError)):
                result.extra["damaged_zst"] += 1
                if isinstance(exc, zstd_errors):
                    ctx.state.codex_archive_errors[path] = (mark, type(exc).__name__)
                log_exception(ctx.logger or getLogger(__name__), f"codex archive {path.name}", exc)
    if latest:
        result.limits = dict(latest, machine=ctx.config.machine, source="session log")
    return result
