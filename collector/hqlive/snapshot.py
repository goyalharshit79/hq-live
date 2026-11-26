from datetime import timedelta

from .util import atomic_json, local_time


def build(machine, now, runs, totals, limits, heartbeat):
    ordered = sorted(runs, key=lambda run: run.updated_at, reverse=True)
    cutoff = now - timedelta(hours=24)
    running = [run.to_dict() for run in ordered if run.status in ("running", "waiting")]
    recent = sorted(
        (run for run in ordered if run.status in ("done", "failed")
         and local_time(run.ended_at or run.updated_at) >= cutoff),
        key=lambda run: run.ended_at or run.updated_at, reverse=True)
    stamp = now.isoformat(timespec="milliseconds")
    return {
        "schema": 1, "generated_at": stamp,
        "machines": {machine: {"online": True, "last_seen": stamp, "stale": False, "offline_since": None}},
        "running": running, "recent_finished": [run.to_dict() for run in recent[:200]],
        "totals": totals, "limits": limits, "heartbeats": {machine: heartbeat},
    }


def write(data, machine, snapshot):
    atomic_json(data / f"agents-{machine}.json", snapshot)
