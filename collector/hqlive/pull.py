
import json
import os
import subprocess
from threading import Lock

from .logsetup import setup
from .util import atomic_json, iso_local, local_time, read_json

publication_lock = Lock()


def snapshot_path(config):
    return config.data / "pulled" / "agents-B.json"


def state_path(config):
    return config.data / "state" / "pull-B.json"


def load_snapshot(path):
    snapshot = read_json(path, {})
    if not isinstance(snapshot, dict) or type(snapshot.get("schema")) is not int or snapshot["schema"] != 1:
        raise ValueError("invalid snapshot schema")
    return snapshot


def cached_snapshot(config):
    try:
        return load_snapshot(snapshot_path(config))
    except (OSError, ValueError):
        return {}


def pull(config):
    path = snapshot_path(config)
    temporary = path.with_suffix(".json.tmp")
    path.parent.mkdir(parents=True, exist_ok=True)
    logger = setup(config.data, "A")
    incoming = None
    try:
        temporary.unlink(missing_ok=True)
        subprocess.run(
            ["scp", "-B", "-o", "BatchMode=yes", "-o", "ConnectTimeout=5",
             f"{config.b_host}:{config.b_remote_snapshot}", str(temporary)],
            check=True, timeout=15, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
        incoming = load_snapshot(temporary)
    except (OSError, ValueError, subprocess.SubprocessError) as exc:
        logger.warning("Worker pull failed (%s)", type(exc).__name__)

    with publication_lock:
        now = local_time()
        old = read_json(state_path(config), {})
        if incoming:
            try:
                os.replace(temporary, path)
            except OSError as exc:
                logger.warning("Worker snapshot replacement failed (%s)", type(exc).__name__)
                incoming = None
        temporary.unlink(missing_ok=True)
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
        atomic_json(state_path(config), state)
    return state
