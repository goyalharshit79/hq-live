import argparse
import json
import sqlite3
from collections import Counter
from contextlib import closing
from dataclasses import replace
from pathlib import Path
from threading import Event
from time import perf_counter

from . import __version__, limits, snapshot, store
from .config import (
    SOURCE_NAMES,
    Config,
    default_config_dict,
    default_data_dir,
    expand_path,
    probe_source,
    probe_sources,
)
from .logsetup import log_exception, setup
from .prices import Prices
from .projects import Projects
from .source import Context
from .sources import claude, codex, opencode
from .state import State
from .util import atomic_json, local_time, read_json, writer_lock

_SOURCES = (("claude", claude), ("codex", codex), ("opencode", opencode), ("limits", limits))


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


def collect(config, state=None, logger=None):
    started = perf_counter()
    config.data.mkdir(parents=True, exist_ok=True)
    if logger is None:
        logger = setup(config.data, config.machine)

    with writer_lock(config.data):
        now = local_time()
        if state is None:
            state = State(config)
        else:
            state.refresh_if_changed()

        def load_prices(path):
            try:
                return Prices(path, state=state)
            except (OSError, ValueError, TypeError, AttributeError, KeyError) as exc:
                log_exception(logger, path.name, exc)
                ctx_errors.append(f"{path.name}: {type(exc).__name__}")
                return Prices(None)

        ctx_errors = []
        ctx = Context(config, state, Projects(), load_prices(config.data / "prices.json"),
                      now, ctx_errors, logger)
        state.prune(int(ctx.cutoff.timestamp() * 1_000_000_000))
        source_ms = {}

        def record(name, start):
            source_ms[name] = round((perf_counter() - start) * 1000, 1)

        runs, usage, statuses, limit_data, parse_errors, skipped, damaged = [], [], {}, {}, {}, 0, 0
        launch_times = {}
        launches = {}
        desktop_matches = 0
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
            if name == "claude":
                desktop_matches = result.extra.get("desktop_matches", 0)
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
            "source_ms": source_ms, "desktop_matches": desktop_matches,
        }
        result = snapshot.build(config.machine, now, runs, state.store_cache.totals, limit_data, heartbeat)
        # The heartbeat must be complete before the atomic snapshot write.
        record("snapshot", snapshot_started)
        heartbeat["pass_ms"] = round((perf_counter() - started) * 1000, 1)
        snapshot.write(config.data, result)

        elapsed = (perf_counter() - started) * 1000
        if heartbeat["errors"]:
            logger.warning("%s", "; ".join(heartbeat["errors"]))
        state.pass_count += 1
        if state.pass_count % 20 == 0 or elapsed > 200:
            logger.info("Collected in %.1f ms; source_ms=%s; runs=%s; parse_errors=%s",
                        elapsed, source_ms, heartbeat["run_counts"], parse_errors)
        return heartbeat, round(elapsed, 1)


def _run(config, once):
    logger = setup(config.data, config.machine)
    state = State(config)
    stop = Event()
    try:
        while True:
            started = perf_counter()
            try:
                heartbeat, elapsed = collect(config, state, logger)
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


def init_data(data=None, *, as_json=False):
    data_path = default_data_dir() if data is None else expand_path(data)
    data_path.mkdir(parents=True, exist_ok=True)
    config_path = data_path / "config.json"
    created = False
    if not config_path.exists():
        atomic_json(config_path, default_config_dict(), indent=2)
        created = True
    try:
        config = Config.load(data_path)
    except (OSError, ValueError, TypeError) as exc:
        payload = {
            "ok": False,
            "data": str(data_path),
            "config": {"path": str(config_path), "created": created, "status": f"error: {type(exc).__name__}"},
            "error": str(exc) if isinstance(exc, ValueError) else type(exc).__name__,
        }
        if as_json:
            print(json.dumps(payload, ensure_ascii=True, indent=2))
        else:
            print(f"Invalid configuration at {config_path}: {payload['error']}")
        return 1

    sources = probe_sources(config)
    settings = read_json(config_path, {})
    discovered = {name: {key: sources[name][key] for key in ("path", "origin")}
                  for name in SOURCE_NAMES if sources[name]["status"] != "disabled"}
    if settings.get("discovered_paths") != discovered:
        settings["discovered_paths"] = discovered
        atomic_json(config_path, settings, indent=2)
    payload = {
        "ok": True,
        "version": __version__,
        "machine": config.machine,
        "data": str(config.data),
        "config": {"path": str(config_path), "created": created, "status": "ok"},
        "sources": sources,
    }
    if as_json:
        print(json.dumps(payload, ensure_ascii=True, indent=2))
    else:
        action = "Created" if created else "Validated existing"
        print(f"HQ Live {__version__} ({config.machine})")
        print(f"Data folder: {config.data}")
        print(f"Config: {action} {config_path}")
        _print_sources(sources)
    return 0


def _print_sources(sources, *, candidates=False):
    print(f"{'Source':<16} {'Status':<15} {'Sessions':>8}  {'Newest':<30} Path")
    for name, info in sources.items():
        print(f"{name:<16} {info['status']:<15} {info['session_count']:>8}  "
              f"{info['newest_at'] or '-':<30} {info['path']}")
        if info["status"] != "found" or name == "claude_desktop":
            print(f"  {info['detail']}. {info.get('hint', '')}".rstrip())
        if candidates:
            for item in info.get("candidates", []):
                print(f"  {item['origin']} | {item['status']} ({item['session_count']}) | {item['path']}")
                print(f"    {item['decision']}. {item['detail']}.")


def list_sources(config, *, as_json=False):
    sources = {name: probe_source(config, name) for name in SOURCE_NAMES}
    if as_json:
        print(json.dumps({"sources": sources}, ensure_ascii=True, indent=2))
    else:
        _print_sources(sources, candidates=True)
    return 0


def _check_database_readonly(db_path: Path):
    if not db_path.exists():
        return {"path": str(db_path), "status": "missing", "tables": []}, [
            f"Database missing: {db_path}. Run 'hqlive run --once --data \"{db_path.parent}\"' to initialize output."
        ]
    try:
        with closing(sqlite3.connect(db_path.resolve().as_uri() + "?mode=ro", uri=True, timeout=2)) as db:
            tables = sorted(row[0] for row in db.execute(
                "SELECT name FROM sqlite_master WHERE type='table'"))
            user_version = db.execute("PRAGMA user_version").fetchone()[0]
    except (OSError, sqlite3.Error) as exc:
        return {"path": str(db_path), "status": f"error: {type(exc).__name__}", "tables": []}, [
            f"Database unreadable ({type(exc).__name__}): {db_path}"
        ]
    missing = [t for t in store.EXPECTED_TABLES if t not in tables]
    if missing:
        return {"path": str(db_path), "status": "invalid", "tables": tables}, [
            f"Database missing expected tables: {', '.join(missing)}"
        ]
    if user_version != 1:
        return {"path": str(db_path), "status": "invalid", "tables": tables}, [
            f"Unexpected database schema version: {user_version} (expected 1)"
        ]
    return {"path": str(db_path), "status": "ok", "tables": tables}, []


def doctor(data=None, *, as_json=False, collection_only=False):
    now = local_time()
    data_path = default_data_dir() if data is None else expand_path(data)
    config_path = data_path / "config.json"
    diagnostics = []

    config_status = "default"
    config = None
    if config_path.exists():
        try:
            config = Config.load(data_path)
            config_status = "ok"
        except (OSError, ValueError, TypeError) as exc:
            config_status = f"error: {type(exc).__name__}"
            diagnostics.append(f"Invalid config.json ({type(exc).__name__}): {config_path}")
            config = Config(data_path)
    else:
        config = Config(data_path)

    sources = {}
    if not collection_only:
        sources = probe_sources(config)
        for name, info in sources.items():
            if info["status"] == "unreadable":
                diagnostics.append(f"Enabled source '{name}' is unreadable ({info['detail']}): "
                                   f"{info['path']}. {info.get('hint', '')}".rstrip())

    snapshot_path = data_path / "agents.json"
    stale_after_s = max(config.collect_interval_s * 3, 30)
    snap_info = {
        "path": str(snapshot_path),
        "status": "missing",
        "schema": None,
        "generated_at": None,
        "last_pass": None,
        "age_s": None,
        "stale_after_s": stale_after_s,
        "heartbeat": None,
    }
    if not snapshot_path.exists():
        diagnostics.append(
            f"Snapshot missing: {snapshot_path}. Run 'hqlive run --once --data \"{data_path}\"' "
            f"or verify the scheduled collector task."
        )
    else:
        try:
            snap = read_json(snapshot_path, None)
            if not isinstance(snap, dict):
                raise ValueError("snapshot root must be an object")
            schema = snap.get("schema")
            snap_info["schema"] = schema
            snap_info["generated_at"] = snap.get("generated_at") if isinstance(snap.get("generated_at"), str) else None
            if schema != 1:
                snap_info["status"] = "invalid"
                diagnostics.append(f"Unexpected snapshot schema: {schema!r} (expected 1)")
            else:
                heartbeats = snap.get("heartbeats")
                hb = heartbeats.get("local") if isinstance(heartbeats, dict) else None
                if not isinstance(hb, dict) or not isinstance(hb.get("last_pass"), str):
                    snap_info["status"] = "invalid"
                    diagnostics.append("Snapshot missing 'local' heartbeat timestamp.")
                else:
                    last_pass = hb["last_pass"]
                    age_s = round((now - local_time(last_pass)).total_seconds(), 1)
                    snap_info["last_pass"] = last_pass
                    snap_info["age_s"] = age_s
                    hb_sources = hb.get("sources") if isinstance(hb.get("sources"), dict) else {}
                    hb_errors = hb.get("errors") if isinstance(hb.get("errors"), list) else []
                    safe_errors = [str(err) for err in hb_errors if isinstance(err, str)]
                    snap_info["heartbeat"] = {
                        "last_pass": last_pass,
                        "version": hb.get("version"),
                        "sources": hb_sources,
                        "errors": safe_errors,
                        "run_counts": hb.get("run_counts") if isinstance(hb.get("run_counts"), dict) else {},
                        "pass_ms": hb.get("pass_ms"),
                        "desktop_matches": hb.get("desktop_matches", 0),
                        "skipped_zst": hb.get("skipped_zst", 0),
                        "damaged_zst": hb.get("damaged_zst", 0),
                    }
                    if age_s > stale_after_s:
                        snap_info["status"] = "stale"
                        diagnostics.append(
                            f"Heartbeat is stale ({age_s:.0f}s old; threshold {stale_after_s}s). "
                            f"Check whether the collector task is running."
                        )
                    elif age_s < -60:
                        snap_info["status"] = "invalid"
                        diagnostics.append(f"Heartbeat timestamp is in the future ({age_s:.0f}s).")
                    else:
                        snap_info["status"] = "ok"
                    if safe_errors and not collection_only:
                        diagnostics.append(f"Collector reported errors: {'; '.join(safe_errors)}")
                    for src_name, src_status in ({} if collection_only else hb_sources).items():
                        if (isinstance(src_status, str) and src_status.startswith("error:")
                                and config.source_enabled(src_name)):
                            msg = f"Source '{src_name}' failed during last pass ({src_status})."
                            if msg not in diagnostics:
                                diagnostics.append(msg)
        except (OSError, ValueError, TypeError, OverflowError) as exc:
            snap_info["status"] = f"error: {type(exc).__name__}"
            diagnostics.append(f"Snapshot unreadable or malformed ({type(exc).__name__}): {snapshot_path}")

    db_info, db_diags = _check_database_readonly(data_path / "usage.sqlite")
    diagnostics.extend(db_diags)

    ok = not diagnostics
    report = {
        "ok": ok,
        "version": __version__,
        "machine": config.machine,
        "data": str(config.data),
        "history_days": config.history_days,
        "checked_at": now.isoformat(timespec="milliseconds"),
        "config": {"path": str(config_path), "status": config_status},
        "sources": sources,
        "snapshot": snap_info,
        "database": db_info,
        "diagnostics": diagnostics,
    }
    if as_json:
        print(json.dumps(report, ensure_ascii=True, indent=2))
    else:
        print(f"HQ Live {__version__} ({config.machine}) - {'OK' if ok else 'UNHEALTHY'}")
        print(f"Data folder: {config.data}")
        print(f"Config: {config_status} | {config_path}")
        if sources:
            _print_sources(sources)
        print(f"Snapshot: {snap_info['status']} | last_pass={snap_info['last_pass'] or 'absent'}"
              + (f" ({snap_info['age_s']}s ago)" if snap_info["age_s"] is not None else ""))
        print(f"Database: {db_info['status']} | {db_info['path']}")
        if snap_info["heartbeat"] is not None:
            print("Last heartbeat: " + json.dumps(snap_info["heartbeat"], ensure_ascii=True))
        else:
            print("Last heartbeat: absent")
        for item in diagnostics:
            print(f"Diagnostic: {item}")
    return 0 if ok else 1


def main(argv=None):
    parser = argparse.ArgumentParser(prog="hqlive")
    commands = parser.add_subparsers(dest="command", required=True)
    for name in ("init", "collect", "run", "doctor", "sources"):
        command = commands.add_parser(name)
        command.add_argument("--data", type=Path)
        if name == "run":
            command.add_argument("--once", action="store_true")
        if name == "doctor":
            command.add_argument("--collection-only", action="store_true",
                                 help="check snapshot and database health without probing source files")
        if name in ("init", "doctor", "sources"):
            command.add_argument("--json", action="store_true", dest="as_json")
    args = parser.parse_args(argv)
    try:
        if args.command == "init":
            return init_data(args.data, as_json=args.as_json)
        if args.command == "doctor":
            return doctor(args.data, as_json=args.as_json, collection_only=args.collection_only)
        config = Config.load(args.data)
        if args.command == "sources":
            return list_sources(config, as_json=args.as_json)
        if args.command == "run":
            return _run(config, args.once)
        heartbeat, elapsed = collect(config)
        print(json.dumps(dict(heartbeat, elapsed_ms=elapsed), ensure_ascii=True))
        return 0
    except (OSError, ValueError, TypeError, AttributeError, KeyError, sqlite3.Error) as exc:
        print(f"{args.command} failed ({type(exc).__name__})")
        return 1
