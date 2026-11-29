import os
import re
from pathlib import Path

from ..source import SourceResult, make_run
from ..util import excerpt, iso_local, local_time, pid_alive, read_json


def _meta(path):
    data = read_json(path, {})
    if not data:
        return {}
    fields = ("name", "workdir", "start", "end", "exitCode", "pid", "parent")
    return dict({key: data.get(key) for key in fields}, command=excerpt(data.get("command"), 500))


def _brief(path):
    with path.open(encoding="utf-8-sig", errors="replace") as stream:
        return excerpt(stream.read(4096), 500)


def _tail(path):
    with path.open("rb") as stream:
        stream.seek(max(0, path.stat().st_size - 4096))
        return excerpt(stream.read(4096).decode("utf-8", errors="replace")[-1000:], 1000)


def _orch_log(path, *, failed):
    with path.open("rb") as stream:
        matches = re.findall(rb"\b(t\d+) dispatched\b", stream.read(8192))
    tasks = list(dict.fromkeys(match.decode("ascii") for match in matches))
    return tasks, _tail(path) if failed else ""


def collect(ctx):
    root = ctx.config.jobs_dir
    try:
        with os.scandir(root) as entries:
            paths = [Path(entry.path) / "meta.json" for entry in entries if entry.is_dir()]
    except (FileNotFoundError, NotADirectoryError):
        paths = []
        result = SourceResult()
    else:
        result = SourceResult(status="ok")
    seen = set()
    cutoff = ctx.cutoff.timestamp()
    for path in paths:
        key = str(path)
        seen.add(key)
        try:
            try:
                stat = path.stat()
            except FileNotFoundError:
                seen.discard(key)
                continue
            if stat.st_mtime < cutoff:
                seen.discard(key)
                continue
            data = ctx.state.cached(path, _meta, {}, max_age=True, mtime_only=True, stat=stat,
                                    cache_version=1)
            if not data:
                continue
            name = data.get("name") or path.parent.name
            started = iso_local(data["start"]) if data.get("start") else iso_local(stat.st_mtime)
            ended = iso_local(data["end"]) if data.get("end") else None
            pid, code = data.get("pid"), data.get("exitCode")
            if ended or code is not None:
                status, detail = ("done", "exit 0") if code == 0 else ("failed", f"exit {code}")
            elif pid:
                status, detail = ("running", "busy") if pid_alive(int(pid)) else ("failed", "dead")
            elif (ctx.now - local_time(started)).total_seconds() >= 60:
                status, detail = "failed", "failed to start"
            else:
                status, detail = "running", "starting"
            tool = "orchestrator" if name.startswith("orch-") else "job"
            task = data["command"]
            report, tasks = "", []
            log = path.parent / "out.log"
            if tool == "orchestrator":
                brief = ctx.config.orchestrator_home / "briefs" / f"{name}.md"
                task = ctx.state.cached(brief, _brief, "", max_age=True)
                failed = status == "failed"
                tasks, report = ctx.state.cached(
                    log, lambda path: _orch_log(path, failed=failed), ([], ""),
                    max_age=True, cache_version="dispatch-and-tail" if failed else "dispatch")
            elif status == "failed":
                report = ctx.state.cached(log, _tail, "", max_age=True)
            agg = {"tool": tool, "cwd": data.get("workdir") or "", "started": started,
                   "updated": ended or iso_local(stat.st_mtime), "task": task, "report": report}
            parent = data.get("parent")
            run = make_run(ctx, path, stat, agg, name, status, detail, title=name, ended=ended,
                           parent_id=parent if isinstance(parent, str) and parent else None)
            run.kind = "job"
            run.children.extend(f"orchestrator:{ctx.config.machine}:{tid}" for tid in tasks)
            result.runs.append(run)
        except (OSError, ValueError, TypeError, AttributeError, KeyError, OverflowError) as exc:
            ctx.errors.append(f"jobs file: {type(exc).__name__}")
    for key in ctx.state.metadata.keys() - seen:
        path = Path(key)
        if path.name == "meta.json" and path.parent.parent == root:
            del ctx.state.metadata[key]
            ctx.state.dirty = True
    return result
