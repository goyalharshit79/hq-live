
from ..models import tokens
from ..source import SourceResult, make_run
from ..util import iso_local, read_json


def _meta(path):
    data = read_json(path, {})
    fields = ("id", "agent", "title", "cwd", "status", "model", "effort", "created",
              "started", "updated", "finished", "parent", "duration_s", "cost_usd", "tokens",
              "claude_session", "session_id")
    return {key: data[key] for key in fields if key in data}


def collect(ctx):
    root = ctx.config.orchestrator_home / "runs"
    if not root.is_dir():
        return SourceResult()
    result = SourceResult(status="ok")
    for path, stat in ctx.files(root.glob("*/meta.json")):
        try:
            data = ctx.state.cached(path, _meta, {}, max_age=True, cache_version=1)
            if not data:
                continue
            detail = data.get("status") or "done"
            if detail in ("queued", "starting", "running"):
                status = "running"
            elif detail in ("failed", "limit", "lost", "partial", "blocked", "stopped", "error",
                            "killed", "cancelled", "canceled", "aborted", "timeout"):
                status = "failed"
            else:
                status = "done"
            agg = {
                "tool": "orchestrator", "cwd": data.get("cwd") or "", "model": data.get("model"),
                "effort": data.get("effort"), "entrypoint": data.get("agent"),
                "started": iso_local(data.get("started") or data.get("created") or stat.st_mtime),
                "updated": iso_local(data.get("updated") or data.get("finished") or stat.st_mtime),
            }
            parent = data.get("parent")
            launch_session = data.get("claude_session")
            parent_id = None
            if parent:
                parent_id = f"orchestrator:{ctx.config.machine}:{parent}"
            elif launch_session:
                parent_id = f"claude:{ctx.config.machine}:{launch_session}"
            run = make_run(ctx, path, stat, agg, data.get("id") or path.parent.name, status, detail,
                           title=data.get("title") or "",
                           parent_id=parent_id,
                           ended=iso_local(data["finished"]) if data.get("finished") else None)
            run.kind = "task"
            agent, session = data.get("agent"), data.get("session_id")
            if agent in ("codex", "claude") and session:
                run.children.append(f"{agent}:{ctx.config.machine}:{session}")
            if data.get("duration_s") is not None:
                run.duration_s = data["duration_s"]
            usage = data.get("tokens") or {}
            run.tokens = tokens(usage.get("in") or 0, usage.get("out") or 0,
                                usage.get("cache_read") or usage.get("cached") or 0,
                                usage.get("cache_write") or 0,
                                usage.get("reasoning") or 0)
            run.cost_usd = data.get("cost_usd")
            run.cost_source = "source" if run.cost_usd is not None else None
            result.runs.append(run)
        except (OSError, ValueError, TypeError, AttributeError, KeyError, OverflowError) as exc:
            ctx.errors.append(f"orchestrator file: {type(exc).__name__}")
    return result
