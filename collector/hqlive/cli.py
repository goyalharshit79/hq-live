import argparse
import json
import os
import sqlite3
import subprocess
from collections import Counter
from dataclasses import replace
from pathlib import Path
from threading import Event, Thread
from time import perf_counter

from . import __version__, claude_usage, codex_quota, limits, merge, pull, rules_summary, snapshot, store
from .config import Config
from .logsetup import log_exception, setup
from .prices import Prices
from .projects import Projects
from .source import Context
from .sources import claude, codex, jobs, opencode, orchestrator
from .state import State
from .util import local_time, read_json

_SOURCES = (("claude", claude), ("codex", codex), ("opencode", opencode),
            ("jobs", jobs), ("orchestrator", orchestrator), ("limits", limits))


def _refine_claude_parents(runs, by_id, launch_times, launches):
    by_session = {}
    by_machine = {}
    for owner_id, commands in launches.items():
        owner = by_id[owner_id]
        session_id = owner.parent_id if owner.kind == "subagent" else owner.id
        for stamp, tool in commands:
            launch = (local_time(stamp).timestamp(), owner.id)
            by_session.setdefault((session_id, tool), []).append(launch)
            by_machine.setdefault((owner.machine, tool), []).append(launch)

    for run in runs:
        if run.tool not in ("codex", "opencode"):
            continue
        started = local_time(run.started_at).timestamp()
        if run.parent_id:
            parent = by_id.get(run.parent_id)
            if not parent or parent.tool != "claude" or parent.kind != "session":
                continue
            started = launch_times.get(run.id, started)
            candidates = by_session.get((parent.id, run.tool), ())
            earliest, latest = started - 120, started + 0.5
        else:
            candidates = by_machine.get((run.machine, run.tool), ())
            earliest, latest = started - 30, started + 2
        match = max((launch for launch in candidates if earliest <= launch[0] <= latest),
                    key=lambda launch: launch[0], default=None)
        if match:
            run.parent_id = match[1]
            run.kind = "subagent"


def collect(config, state=None, logger=None, account_quota=None):
    started = perf_counter()
    now = local_time()
    config.data.mkdir(parents=True, exist_ok=True)
    if logger is None:
        logger = setup(config.data, config.machine)
    if state is None:
        state = State(config)

    def settings(factory, path):
        try:
            return factory(path, state=state)
        except (OSError, ValueError, TypeError, AttributeError, KeyError) as exc:
            log_exception(logger, path.name, exc)
            ctx_errors.append(f"{path.name}: {type(exc).__name__}")
            return factory(None)

    ctx_errors = []
    ctx = Context(config, state, settings(Projects, config.hub_projects_json),
                  settings(Prices, config.data / "prices.json"), now, ctx_errors, logger)
    state.prune(int(ctx.cutoff.timestamp() * 1_000_000_000), jobs_dir=config.jobs_dir)
    source_ms = {}

    def record(name, start):
        source_ms[name] = round((perf_counter() - start) * 1000, 1)

    runs, usage, statuses, limit_data, parse_errors, skipped, damaged = [], [], {}, {}, {}, 0, 0
    launch_times = {}
    launches = {}
    for name, source in _SOURCES:
        source_started = perf_counter()
        error_count = len(ctx.errors)
        try:
            result = source.collect(ctx)
        except Exception as exc:
            log_exception(logger, name, exc)
            statuses[name] = f"error: {type(exc).__name__}"
            ctx.errors.append(f"{name}: {type(exc).__name__}")
            continue
        finally:
            record(name, source_started)
        runs.extend(result.runs)
        launch_times.update(result.extra.get("launch_times", {}))
        launches.update(result.extra.get("launches", {}))
        usage.extend(result.usage_daily)
        statuses[name] = result.status
        if len(ctx.errors) > error_count and result.status == "ok":
            statuses[name] = f"error: {ctx.errors[error_count]}"
        if result.limits:
            limit_data["claude" if name == "limits" else name] = result.limits
        if name in ("claude", "codex"):
            parse_errors[name] = result.extra.get("parse_errors", 0)
            if parse_errors[name]:
                ctx.errors.append(f"{name}: {parse_errors[name]} malformed JSONL record(s)")
        skipped += result.extra.get("skipped_zst", 0)
        damaged += result.extra.get("damaged_zst", 0)
    by_id = {run.id: run for run in runs}
    _refine_claude_parents(runs, by_id, launch_times, launches)
    linked = {}
    for run in runs:
        parent = by_id.get(run.parent_id)
        if parent:
            children = linked.get(id(parent), parent.children)
            if run.id not in children:
                linked[id(parent)] = [*children, run.id]
    if linked:
        runs = [replace(run, children=linked[id(run)]) if id(run) in linked else run for run in runs]
    store_started = perf_counter()
    # Persist aggregates independently of the database or snapshot. The next
    # pass can rebuild either from those aggregates if publication fails.
    state.save()
    state.store_cache = store.write_pass(config, now, runs, usage, state.store_cache)
    record("store", store_started)
    snapshot_started = perf_counter()
    heartbeat = {
        "last_pass": now.isoformat(timespec="milliseconds"), "version": __version__,
        "sources": statuses, "errors": list(dict.fromkeys(ctx.errors)), "skipped_zst": skipped,
        "damaged_zst": damaged, "parse_errors": parse_errors,
        "run_counts": dict(sorted(Counter(run.tool for run in runs).items())),
        "source_ms": source_ms,
    }
    if account_quota is not None:
        limit_data["codex"] = account_quota
    result = snapshot.build(config.machine, now, runs, state.store_cache.totals, limit_data, heartbeat)
    if config.machine == "B":
        result["usage_daily_recent"] = state.store_cache.recent
    # The heartbeat must be complete before the atomic snapshot write.
    record("snapshot", snapshot_started)
    heartbeat["pass_ms"] = round((perf_counter() - started) * 1000, 1)
    if config.machine == "A":
        with pull.publication_lock(config):
            snapshot.write(config.data, config.machine, result)
    else:
        snapshot.write(config.data, config.machine, result)
    elapsed = (perf_counter() - started) * 1000
    if heartbeat["errors"]:
        logger.warning("%s", "; ".join(heartbeat["errors"]))
    state.pass_count += 1
    if state.pass_count % 20 == 0 or elapsed > 200:
        logger.info("Collected in %.1f ms; source_ms=%s; runs=%s; parse_errors=%s",
                    elapsed, source_ms, heartbeat["run_counts"], parse_errors)
    return heartbeat, round(elapsed, 1)


def _pull_merge(config):
    pull.pull(config)
    merge.merge(config)


def _run(config, once):
    logger = setup(config.data, config.machine)
    state = State(config)
    stop = Event()
    account_quota = None

    def publish_quota(sample):
        nonlocal account_quota
        account_quota = sample

    def pull_loop():
        while not stop.is_set():
            started = perf_counter()
            try:
                _pull_merge(config)
            except Exception as exc:
                log_exception(logger, "pull/merge", exc)
            if once or stop.wait(max(0, config.pull_interval_s - (perf_counter() - started))):
                return

    workers = []
    if config.machine == "A":
        workers.append(Thread(target=pull_loop, name="hqlive-pull", daemon=True))
        if not once:
            workers.append(Thread(target=codex_quota.poll, args=(config, stop, publish_quota, logger),
                                  name="hqlive-codex-quota", daemon=True))
            workers.append(Thread(target=claude_usage.poll, args=(config, stop, logger),
                                  name="hqlive-claude-usage", daemon=True))
            workers.append(Thread(target=rules_summary.poll, args=(config, stop, logger),
                                  name="hqlive-rules-summary", daemon=True))
    for worker in workers:
        worker.start()
    try:
        while True:
            started = perf_counter()
            try:
                heartbeat, elapsed = collect(config, state, logger, account_quota)
                if config.machine == "A":
                    merge.merge(config)
                if once:
                    print(json.dumps(dict(heartbeat, elapsed_ms=elapsed), ensure_ascii=True))
                    return 0
            except Exception as exc:
                log_exception(logger, "collection pass", exc)
                if once:
                    print(f"Collection failed ({type(exc).__name__})")
                    return 1
            stop.wait(max(0, config.collect_interval_s - (perf_counter() - started)))
    except KeyboardInterrupt:
        return 0
    finally:
        stop.set()
        for worker in workers:
            worker.join(timeout=15)


def doctor(config):
    print(f"HQ Live {__version__} machine {config.machine}")
    print(f"Data folder: {config.data}")
    paths = {
        "Claude projects": config.claude_home / "projects",
        "Claude live sessions": config.claude_home / "sessions",
        "Codex rollouts": config.codex_home / "sessions",
        "Codex session index": config.codex_home / "session_index.jsonl",
        "OpenCode": config.opencode_db,
        "Jobs": config.jobs_dir,
        "Orchestrator": config.orchestrator_home,
        "Statusline": config.data / "limits.json",
        "Claude Desktop": config.claude_desktop_data,
        "Hub projects": config.hub_projects_json,
    }
    for name, path in paths.items():
        try:
            path.stat()
            if path.is_dir():
                with os.scandir(path):
                    pass
        except FileNotFoundError:
            availability = "absent"
        except OSError as exc:
            availability = f"unavailable ({type(exc).__name__})"
        else:
            availability = "found"
        print(f"{name}: {availability} | {path}")
    data = read_json(config.data / f"agents-{config.machine}.json", {})
    heartbeat = data.get("heartbeats", {}).get(config.machine)
    print("Last heartbeat: " + (json.dumps(heartbeat, ensure_ascii=True) if heartbeat else "absent"))
    return 0


def main(argv=None):
    parser = argparse.ArgumentParser(prog="hqlive")
    commands = parser.add_subparsers(dest="command", required=True)
    for name in ("collect", "run", "pull", "doctor", "rules"):
        command = commands.add_parser(name)
        command.add_argument("--data", type=Path)
        if name in ("collect", "run"):
            command.add_argument("--machine", required=True, choices=("A", "B"))
        if name == "run":
            command.add_argument("--once", action="store_true")
    args = parser.parse_args(argv)
    try:
        config = Config.load(args.data, getattr(args, "machine", None))
        if args.command == "doctor":
            return doctor(config)
        if args.command == "rules":
            print("rules summary written" if rules_summary.refresh(config, force=True) else "rules summary current")
            return 0
        if args.command == "pull":
            if config.machine != "A":
                parser.error("pull is available on machine A")
            _pull_merge(config)
            return 0
        if args.command == "run":
            return _run(config, args.once)
        heartbeat, elapsed = collect(config)
        if config.machine == "A":
            merge.merge(config)
        print(json.dumps(dict(heartbeat, elapsed_ms=elapsed), ensure_ascii=True))
        return 0
    except (OSError, ValueError, TypeError, AttributeError, KeyError, sqlite3.Error, subprocess.SubprocessError) as exc:
        print(f"{args.command} failed ({type(exc).__name__})")
        return 1
