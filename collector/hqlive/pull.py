
import math
import os
import subprocess
from contextlib import contextmanager

from . import store
from .logsetup import setup
from .models import TOKEN_FIELDS
from .util import atomic_json, iso_local, local_time, read_json, staging_path

_RUN_FIELDS = tuple(key for key in store._RUN_FIELDS if key not in TOKEN_FIELDS)


@contextmanager
def publication_lock(config):
    path = config.data / "state" / "publication.lock"
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("a+b") as lock:
        if os.name == "nt":
            import msvcrt
            lock.seek(0)
            msvcrt.locking(lock.fileno(), msvcrt.LK_LOCK, 1)
        else:
            import fcntl
            fcntl.flock(lock, fcntl.LOCK_EX)
        yield


def snapshot_path(config):
    return config.data / "pulled" / "agents-B.json"


def state_path(config):
    return config.data / "state" / "pull-B.json"


def load_snapshot(path):
    snapshot = read_json(path, {})
    if not isinstance(snapshot, dict) or type(snapshot.get("schema")) is not int or snapshot["schema"] != 1:
        raise ValueError("invalid snapshot schema")
    if any(not isinstance(snapshot.get(key, {}), dict) for key in ("totals", "limits", "heartbeats", "machines")):
        raise ValueError("invalid snapshot objects")
    heartbeats = snapshot.get("heartbeats", {})
    if set(heartbeats) != {"B"} or not isinstance(heartbeats["B"], dict):
        raise ValueError("invalid worker heartbeat")
    if (snapshot.get("machine", "B") != "B"
            or "machines" in snapshot and set(snapshot["machines"]) != {"B"}):
        raise ValueError("invalid snapshot machine")
    if any(not isinstance(snapshot.get(key), list) for key in ("running", "recent_finished", "usage_daily_recent")):
        raise ValueError("invalid snapshot lists")
    for group in ("running", "recent_finished"):
        for run in snapshot[group]:
            if (not isinstance(run, dict) or run.get("machine") != "B"
                    or not _worker_id(run.get("id")) or not _sql_record(run, _RUN_FIELDS)
                    or not isinstance(run.get("tokens"), dict) or set(run["tokens"]) != set(TOKEN_FIELDS)
                    or not _sql_record(run["tokens"], TOKEN_FIELDS)):
                raise ValueError("invalid worker run")
            _timestamp(run["updated_at"])
            if run["ended_at"] is not None:
                _timestamp(run["ended_at"])
    if "generated_at" in snapshot or snapshot["usage_daily_recent"]:
        _timestamp(snapshot.get("generated_at"))
    for row in snapshot["usage_daily_recent"]:
        if (not isinstance(row, dict) or row.get("machine") != "B" or not _worker_id(row.get("run_id"))
                or not isinstance(row.get("day"), str) or not _sql_record(row, store._USAGE_FIELDS)):
            raise ValueError("invalid worker usage")
    codex = snapshot.get("limits", {}).get("codex")
    if codex is not None:
        if not isinstance(codex, dict):
            raise ValueError("invalid worker limits")
        if codex.get("as_of") is not None:
            _timestamp(codex["as_of"])
    return snapshot


def _timestamp(stamp):
    if not isinstance(stamp, str):
        raise ValueError("invalid snapshot timestamp")
    local_time(stamp)


def _worker_id(value):
    return isinstance(value, str) and value.split(":", 2)[1:2] == ["B"] and value.count(":") >= 2


def _sql_record(record, fields):
    return all(key in record and _sql_scalar(record[key]) for key in fields)


def _sql_scalar(value):
    return (value is None or isinstance(value, str)
            or type(value) is int and -2**63 <= value < 2**63
            or type(value) is float and math.isfinite(value))


def cached_snapshot(config):
    try:
        return load_snapshot(snapshot_path(config))
    except (OSError, OverflowError, ValueError):
        return {}


def pull(config):
    path = snapshot_path(config)
    logger = setup(config.data, "A")
    with staging_path(path) as temporary:
        return _pull(config, path, temporary, logger)


def _pull(config, path, temporary, logger):
    incoming = None
    error = None
    try:
        subprocess.run(
            ["scp", "-B", "-o", "BatchMode=yes", "-o", "ConnectTimeout=5",
             f"{config.b_host}:{config.b_remote_snapshot}", str(temporary)],
            check=True, timeout=15, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
        incoming = load_snapshot(temporary)
    except (OSError, OverflowError, ValueError, subprocess.SubprocessError) as exc:
        error = f"pull: {type(exc).__name__}"
        logger.warning("Worker pull failed (%s)", type(exc).__name__)

    with publication_lock(config):
        now = local_time()
        old = read_json(state_path(config), {})
        if incoming:
            try:
                os.replace(temporary, path)
            except OSError as exc:
                error = f"pull: {type(exc).__name__}"
                logger.warning("Worker snapshot replacement failed (%s)", type(exc).__name__)
                incoming = None
        online = incoming is not None
        worker = incoming if online else cached_snapshot(config)
        last_pass = worker.get("heartbeats", {}).get("B", {}).get("last_pass")
        try:
            collector_ok = bool(last_pass and abs((now - local_time(last_pass)).total_seconds()) <= 90)
        except (OverflowError, OSError, TypeError, ValueError):
            collector_ok = False
        state = {
            "online": online, "last_seen": worker.get("generated_at"),
            "offline_since": None if online else old.get("offline_since") or iso_local(now.timestamp()),
            "stale": bool(worker) and not online, "collector_ok": collector_ok,
        }
        if error:
            state["error"] = error
        atomic_json(state_path(config), state)
    return state
