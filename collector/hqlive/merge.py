
from datetime import timedelta

from . import store
from .pull import cached_snapshot, publication_lock, state_path
from .util import atomic_json, iso_local, local_time, read_json


def merge(config):
    with publication_lock(config):
        now = local_time()
        local = read_json(config.data / "agents-A.json", {})
        worker = cached_snapshot(config)
        worker_state = read_json(state_path(config), {
            "online": False, "last_seen": worker.get("generated_at"),
            "offline_since": None, "stale": bool(worker), "collector_ok": False,
        })
        remote_runs = {run["id"]: run for group in ("running", "recent_finished")
                       for run in worker.get(group, [])}
        totals = store.merge_worker(config, now, worker, remote_runs.values())
        runs = {run["id"]: run for group in ("running", "recent_finished")
                for run in local.get(group, [])}
        runs.update(remote_runs)
        running = sorted(
            (run for run in runs.values() if run["status"] in ("running", "waiting")),
            key=lambda run: run["updated_at"], reverse=True)
        cutoff = now - timedelta(hours=24)
        recent = sorted(
            (run for run in runs.values() if run["status"] in ("done", "failed")
             and local_time(run["ended_at"] or run["updated_at"]) >= cutoff),
            key=lambda run: run["ended_at"] or run["updated_at"], reverse=True)
        limits = {}
        if claude := local.get("limits", {}).get("claude"):
            limits["claude"] = claude
        codex = [data.get("limits", {}).get("codex") for data in (local, worker)]
        samples = [sample for sample in codex if sample and sample.get("as_of")]
        if codex[0] and codex[0].get("source") == "account":
            limits["codex"] = codex[0]
        elif samples:
            limits["codex"] = max(samples, key=lambda sample: local_time(sample["as_of"]))
        a_state = local.get("machines", {}).get("A", {
            "online": False, "last_seen": None, "offline_since": None, "stale": False,
        })
        heartbeats = dict(local.get("heartbeats", {}), **worker.get("heartbeats", {}))
        if error := worker_state.get("error"):
            heartbeat = heartbeats.get("A", {})
            heartbeats["A"] = dict(heartbeat, errors=[*heartbeat.get("errors", []), error])
        result = {
            "schema": 1, "generated_at": iso_local(now.timestamp()),
            "machines": {"A": a_state, "B": worker_state},
            "running": running, "recent_finished": recent[:200],
            "totals": totals, "limits": limits,
            "heartbeats": heartbeats,
        }
        atomic_json(config.data / "agents.json", result)
        return result
