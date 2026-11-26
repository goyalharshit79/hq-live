import sqlite3
from contextlib import closing
from dataclasses import dataclass
from datetime import date, timedelta

from .models import TOKEN_FIELDS
from .state import sqlite_marks
from .util import iso_local, local_time

_SCHEMA = """
CREATE TABLE IF NOT EXISTS runs (
  id TEXT PRIMARY KEY, tool TEXT, kind TEXT, machine TEXT, status TEXT, status_detail TEXT,
  title TEXT, project TEXT, cwd TEXT, branch TEXT, model TEXT, effort TEXT, entrypoint TEXT,
  started_at TEXT, updated_at TEXT, ended_at TEXT, duration_s INTEGER,
  input INTEGER, output INTEGER, cache_read INTEGER, cache_write INTEGER, reasoning INTEGER, total INTEGER,
  cost_usd REAL, cost_source TEXT, tool_calls INTEGER, parent_id TEXT,
  task_excerpt TEXT, report_excerpt TEXT, source_path TEXT
);
CREATE TABLE IF NOT EXISTS usage_daily (
  run_id TEXT, day TEXT, model TEXT, tool TEXT, machine TEXT, project TEXT,
  input INTEGER, output INTEGER, cache_read INTEGER, cache_write INTEGER, reasoning INTEGER, total INTEGER,
  cost_usd REAL, PRIMARY KEY (run_id, day, model)
);
CREATE INDEX IF NOT EXISTS runs_updated ON runs(updated_at);
CREATE INDEX IF NOT EXISTS usage_day ON usage_daily(day);
PRAGMA user_version=1;
"""
_RUN_FIELDS = (
    "id", "tool", "kind", "machine", "status", "status_detail", "title", "project",
    "cwd", "branch", "model", "effort", "entrypoint", "started_at", "updated_at",
    "ended_at", "duration_s", *TOKEN_FIELDS, "cost_usd", "cost_source",
    "tool_calls", "parent_id", "task_excerpt", "report_excerpt", "source_path",
)
_USAGE_FIELDS = ("run_id", "day", "model", "tool", "machine", "project", *TOKEN_FIELDS, "cost_usd")
_USAGE_KEY = ("run_id", "day", "model")


def _upsert_sql(table, columns, key):
    values = ", ".join("?" for _ in columns)
    updates = ", ".join(f"{column}=excluded.{column}" for column in columns if column not in key)
    change = " OR ".join(f"{table}.{column} IS NOT excluded.{column}"
                         for column in columns if column not in key)
    return (f"INSERT INTO {table} ({', '.join(columns)}) VALUES ({values}) "
            f"ON CONFLICT ({', '.join(key)}) DO UPDATE SET {updates} WHERE {change}")


_UPSERT_RUN = _upsert_sql("runs", _RUN_FIELDS, ("id",))
_UPSERT_USAGE = _upsert_sql("usage_daily", _USAGE_FIELDS, _USAGE_KEY)


@dataclass
class PassCache:
    marks: list
    runs: dict
    usage: dict
    oldest_run: str | None
    prune_day: str
    today: date
    totals: dict
    recent: list


def write_pass(config, now, runs, usage, cache):
    marks = sqlite_marks(config.data / "usage.sqlite")
    if cache is not None and cache.marks != marks:
        cache = None
    cutoff = now - timedelta(days=config.history_days)
    oldest = iso_local(cutoff.timestamp())
    run_cutoff = cutoff.isoformat()
    oldest_day = cutoff.date().isoformat()
    today = now.date()
    run_rows = {run.id: _run_values(vars(run)) for run in runs
                if run.updated_at >= run_cutoff}
    usage_rows = {(row.run_id, row.day, row.model): _usage_values(vars(row)) for row in usage}
    changed_runs = [row for key, row in run_rows.items()
                    if cache is None or row != cache.runs.get(key)]
    changed_usage = [row for key, row in usage_rows.items()
                     if cache is None or row != cache.usage.get(key)]
    known_runs = {run.id for run in runs}
    removed_usage = [] if cache is None else [
        key for key in cache.usage.keys() - usage_rows.keys() if key[0] in known_runs]
    prune = (cache is None or cache.prune_day != oldest_day
             or (cache.oldest_run is not None and cache.oldest_run < oldest))
    refresh = (cache is None or cache.today != today or changed_usage or removed_usage
               or (prune and cache.prune_day != oldest_day))
    if not (prune or refresh or changed_runs):
        return cache

    with closing(_connect(config)) as db:
        version = db.execute("PRAGMA data_version").fetchone()
        if cache is None:
            previous = {key: None for key in db.execute(
                "SELECT run_id, day, model FROM usage_daily WHERE machine = ?", (config.machine,))}
            removed_usage = [key for key in previous if key[0] in known_runs and key not in usage_rows]
        else:
            previous = cache.usage
        if prune or changed_runs or changed_usage or removed_usage:
            with db:
                if prune:
                    _prune(db, cutoff)
                if removed_usage:
                    db.executemany("DELETE FROM usage_daily WHERE run_id = ? AND day = ? AND model = ?",
                                   removed_usage)
                if changed_runs:
                    db.executemany(_UPSERT_RUN, changed_runs)
                if changed_usage:
                    db.executemany(_UPSERT_USAGE, changed_usage)
        oldest_run = db.execute("SELECT MIN(updated_at) FROM runs").fetchone()[0]
        if refresh:
            totals = _summary(db, today)
            recent = _recent_usage(db, config.machine, today)
        else:
            totals, recent = cache.totals, cache.recent
        # A pull/merge can import worker rows on A while a pass is in progress.
        # Pick up concurrent commits on the next pass rather than caching this view.
        marks_during_read = sqlite_marks(config.data / "usage.sqlite")
        stable = db.execute("PRAGMA data_version").fetchone() == version
    marks = sqlite_marks(config.data / "usage.sqlite")
    # Closing the last connection can checkpoint and remove the WAL.
    if marks != marks_during_read and marks[1] is not None:
        stable = False
    retained_usage = {key: row for key, row in previous.items()
                      if key[0] not in known_runs and key[1] >= oldest_day}
    retained_usage.update(usage_rows)
    return PassCache(marks if stable else [], run_rows, retained_usage, oldest_run, oldest_day,
                     today, totals, recent)


def _run_values(run):
    return tuple(run["tokens"][field] if field in TOKEN_FIELDS else run[field]
                 for field in _RUN_FIELDS)


def _usage_values(row):
    return tuple(row[field] for field in _USAGE_FIELDS)


def _recent_usage(db, machine, today):
    if machine != "B":
        return []
    rows = db.execute(
        "SELECT * FROM usage_daily WHERE machine = ? AND day >= ? AND day <= ?",
        (machine, (today - timedelta(days=1)).isoformat(), today.isoformat()))
    return [dict(zip(_USAGE_FIELDS, row, strict=True)) for row in rows]


def _connect(config):
    db = sqlite3.connect(config.data / "usage.sqlite")
    try:
        if db.execute("PRAGMA user_version").fetchone()[0] == 0:
            db.execute("PRAGMA journal_mode=WAL")
            db.executescript(_SCHEMA)
        return db
    except BaseException:
        db.close()
        raise


def merge_worker(config, now, worker, runs):
    with closing(_connect(config)) as db, db:
        cutoff = now - timedelta(days=config.history_days)
        _prune(db, cutoff)
        stamp = worker.get("generated_at")
        if stamp:
            db.execute("""CREATE TABLE IF NOT EXISTS worker_import (
                machine TEXT PRIMARY KEY, generated_at TEXT NOT NULL
            )""")
            previous = db.execute("SELECT generated_at FROM worker_import WHERE machine = 'B'").fetchone()
            if previous != (stamp,):
                _import_worker(db, worker, runs, cutoff)
                db.execute("INSERT OR REPLACE INTO worker_import VALUES ('B', ?)", (stamp,))
        return _summary(db, now.date())


def _prune(db, cutoff):
    db.execute("DELETE FROM runs WHERE updated_at < ?", (iso_local(cutoff.timestamp()),))
    db.execute("DELETE FROM usage_daily WHERE day < ?", (cutoff.date().isoformat(),))


def _import_worker(db, worker, runs, cutoff):
    oldest = iso_local(cutoff.timestamp())
    db.executemany(_UPSERT_RUN, (_run_values(run) for run in runs if run["updated_at"] >= oldest))
    if "usage_daily_recent" in worker:
        # The two exported days are complete. Replace that range so a
        # source correction can also remove a formerly exported row.
        day = local_time(worker["generated_at"]).date()
        before = (day - timedelta(days=1)).isoformat()
        db.execute("DELETE FROM usage_daily WHERE machine = 'B' AND day BETWEEN ? AND ?",
                   (before, day.isoformat()))
        db.executemany(_UPSERT_USAGE, (_usage_values(row)
                                       for row in worker["usage_daily_recent"]
                                       if row["day"] >= cutoff.date().isoformat()))


def _summary(db, today):
    end = today.isoformat()
    return {"today": _totals(db, end, end),
            "last_7d": _totals(db, (today - timedelta(days=6)).isoformat(), end)}


def _totals(db, start, end):
    by_tool = {tool: {"total": 0, "cost_usd": 0} for tool in ("claude", "codex", "opencode")}
    projects = {}
    models = {}
    rows = db.execute("""
        SELECT tool, project, model, SUM(total), COALESCE(SUM(cost_usd), 0)
        FROM usage_daily WHERE day BETWEEN ? AND ? GROUP BY tool, project, model
    """, (start, end))
    for tool, project, model, total, cost in rows:
        tool_data = by_tool.setdefault(tool, {"total": 0, "cost_usd": 0})
        project_data = projects.setdefault(project, {"project": project, "total": 0, "cost_usd": 0, "by_model": {}})
        model_data = models.setdefault((tool, model), {"tool": tool, "model": model, "total": 0, "cost_usd": 0})
        for group in (tool_data, project_data, model_data):
            group["total"] += total
            group["cost_usd"] += cost
        breakdown = project_data["by_model"]
        breakdown[model] = breakdown.get(model, 0) + total
    return {"by_tool": by_tool,
            "by_project": sorted(projects.values(), key=lambda row: (-row["total"], row["project"])),
            "by_model": sorted(models.values(), key=lambda row: (-row["total"], row["model"], row["tool"]))}
