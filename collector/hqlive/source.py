from dataclasses import dataclass, field
from datetime import datetime, timedelta
from logging import Logger
from typing import Protocol

from .config import Config
from .models import TOKEN_FIELDS, Run, UsageRow, tokens
from .prices import Prices
from .projects import Projects
from .state import State
from .util import excerpt, iso_local, local_time


@dataclass
class SourceResult:
    runs: list[Run] = field(default_factory=list)
    usage_daily: list[UsageRow] = field(default_factory=list)
    limits: dict | None = None
    status: str = "absent"
    extra: dict = field(default_factory=dict)


@dataclass
class Context:
    config: Config
    state: State
    projects: Projects
    prices: Prices
    now: datetime
    errors: list[str] = field(default_factory=list)
    logger: Logger | None = None

    @property
    def cutoff(self):
        return self.now - timedelta(days=self.config.history_days)

    def files(self, paths, *, include_old=False):
        cutoff = self.cutoff.timestamp()
        for path in paths:
            try:
                stat = path.stat()
            except FileNotFoundError:
                continue
            if include_old or stat.st_mtime >= cutoff:
                yield path, stat


class Source(Protocol):
    def collect(self, ctx: Context) -> SourceResult: ...


def track_time(agg, stamp):
    if stamp:
        stamp = iso_local(stamp)
        agg["started"] = min(agg.get("started", stamp), stamp)
        agg["updated"] = max(agg.get("updated", stamp), stamp)
    return stamp


def track_model(agg, model):
    if model:
        agg["model"] = model
        models = agg.setdefault("models", [])
        if model not in models:
            models.append(model)


def add_usage(agg, stamp, model, amounts, cache_5m=0, cache_1h=0):
    key = model or ""
    day = stamp[:10]
    bucket = agg.setdefault("daily", {}).setdefault(day, {}).setdefault(
        key, [0] * (len(TOKEN_FIELDS) + 2))
    for index, field in enumerate(TOKEN_FIELDS):
        bucket[index] += amounts[field]
    bucket[-2] += cache_5m
    bucket[-1] += cache_1h


def make_run(ctx, path, stat, agg, native_id, status, detail, *,
             title="", parent_id=None, ended=None, model_fallback=None):
    last = iso_local(stat.st_mtime)
    started = agg.get("started", last)
    updated = agg.get("updated", last)
    ended = (ended or updated) if status in ("done", "failed") else None
    end = local_time(ended) if ended else ctx.now
    model = agg.get("model") or model_fallback
    cwd = agg.get("cwd", "")
    models = agg.get("models") or ([model] if model else [])
    kind = "subagent" if parent_id else "session"
    return Run(
        id=f"{agg['tool']}:{ctx.config.machine}:{native_id}", tool=agg["tool"], kind=kind,
        machine=ctx.config.machine, status=status, status_detail=detail,
        title=excerpt(title or agg.get("task"), 120 if title else 80) or excerpt(native_id, 120),
        project=ctx.projects.match(cwd), cwd=cwd, branch=agg.get("branch"),
        model=model, models=models, effort=agg.get("effort"), entrypoint=agg.get("entrypoint"),
        started_at=started, updated_at=updated, ended_at=ended,
        idle_since=None if status == "running" else updated,
        duration_s=max(0, int((end - local_time(started)).total_seconds())),
        tokens=tokens(), cost_usd=None, cost_source=None, tool_calls=agg.get("tool_calls", 0),
        parent_id=parent_id, children=[], task_excerpt=agg.get("task", ""),
        report_excerpt=agg.get("report", ""), source_path=str(path),
    )


def append_run(ctx, result, run, agg):
    costs = []
    for day, models in agg.get("daily", {}).items():
        for model, values in models.items():
            amounts = dict(zip(TOKEN_FIELDS, values[:-2], strict=True))
            cost = ctx.prices.cost(model, amounts, *values[-2:])
            costs.append(cost)
            for field, amount in amounts.items():
                run.tokens[field] += amount
            if day >= ctx.cutoff.date().isoformat():
                result.usage_daily.append(UsageRow(
                    run.id, day, model or "", run.tool, run.machine, run.project,
                    **amounts, cost_usd=cost))
    if agg.get("cumulative"):
        run.tokens = agg["cumulative"]
    if not costs:
        costs.append(ctx.prices.cost(run.model, run.tokens))
    if all(cost is not None for cost in costs):
        run.cost_usd = sum(costs)
        run.cost_source = "estimate"
    result.runs.append(run)
    result.extra["parse_errors"] = result.extra.get("parse_errors", 0) + agg["parse_errors"]
