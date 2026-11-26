import json
import sqlite3
from contextlib import closing
from dataclasses import replace
from logging import getLogger

import pytest

from hqlive import store
from hqlive.cli import collect
from hqlive.sources import codex, opencode
from hqlive.state import State
from hqlive.util import local_time

from test_collector import config, jsonl, records, stamp, write_json


def _opencode_db(path, now):
    with closing(sqlite3.connect(path)) as db, db:
        db.executescript("""
            PRAGMA journal_mode=WAL;
            CREATE TABLE session(
                id TEXT PRIMARY KEY, parent_id TEXT, directory TEXT, title TEXT, model TEXT,
                time_created INTEGER, time_updated INTEGER);
            CREATE TABLE message(
                id TEXT PRIMARY KEY, session_id TEXT, time_created INTEGER,
                time_updated INTEGER, data TEXT);
            CREATE INDEX message_session ON message(session_id);
            CREATE TABLE part(
                id TEXT PRIMARY KEY, message_id TEXT, session_id TEXT, time_created INTEGER,
                time_updated INTEGER, data TEXT);
            CREATE INDEX part_session ON part(session_id);
        """)
        db.executemany("INSERT INTO session VALUES (?, NULL, ?, ?, ?, ?, ?)", (
            (f"s{i}", r"E:\Demo\Core", f"Session {i}", '{"id":"demo"}', now, now)
            for i in range(1310)))
        message = json.dumps({
            "role": "assistant", "modelID": "demo", "cost": .01,
            "time": {"created": now, "completed": now}, "tokens": {"input": 37, "output": 2},
        })
        db.executemany("INSERT INTO message VALUES (?, ?, ?, ?, ?)", (
            (f"m{i}", f"s{i % 1310}", now, now, message) for i in range(2656)))
        # Match the worker's approximate on-disk size as well as its row counts.
        payload = "x" * 48_000
        parts = tuple(json.dumps({"type": kind, "payload": payload}) for kind in ("tool", "text"))
        db.executemany("INSERT INTO part VALUES (?, ?, ?, ?, ?, ?)", (
            (f"p{i}", f"m{i % 2656}", f"s{(i % 2656) % 1310}", now, now, parts[i % 2])
            for i in range(11831)))


@pytest.mark.slow
def test_steady_collector_pass(config, monkeypatch):
    config = replace(config, machine="B")
    now = local_time()
    _opencode_db(config.opencode_db, int(now.timestamp() * 1000))
    claude_records = records("claude.jsonl")
    stamp(claude_records, now)
    for i in range(34):
        jsonl(config.claude_home / "projects" / "demo" / f"session-{i}.jsonl", claude_records)

    rollout_dir = config.codex_home / "sessions" / now.strftime("%Y/%m/%d")
    codex_records = records("codex.jsonl")
    stamp(codex_records, now)
    for i in range(30):
        codex_records[0]["payload"]["id"] = f"codex-{i}"
        path = rollout_dir / f"rollout-{i}.jsonl"
        if codex.zstd is not None and i < 20:
            rollout_dir.mkdir(parents=True, exist_ok=True)
            payload = b"".join(json.dumps(row).encode() + b"\n" for row in codex_records)
            path.with_suffix(".jsonl.zst").write_bytes(codex.zstd.compress(payload))
        else:
            jsonl(path, codex_records)

    for i in range(45):
        write_json(config.jobs_dir / f"job-{i}" / "meta.json",
                   {"name": f"job-{i}", "start": now.isoformat(), "end": now.isoformat(),
                    "exitCode": 0, "command": "python -V"})
    for i in range(6):
        write_json(config.orchestrator_home / "runs" / f"run-{i}" / "meta.json",
                   {"id": f"run-{i}", "created": now.isoformat(), "status": "done"})

    state = State(config)
    logger = getLogger(__name__)
    warm, warm_ms = collect(config, state, logger)
    assert warm["errors"] == []
    assert warm["run_counts"] == {
        "claude": 34, "codex": 30, "job": 45, "opencode": 1310, "orchestrator": 6,
    }
    assert warm["skipped_zst"] == 0
    monkeypatch.setattr(opencode, "_harvest", lambda *_: pytest.fail("unchanged OpenCode DB was queried"))
    monkeypatch.setattr(opencode, "_emit", lambda *_: pytest.fail("unchanged OpenCode runs were rebuilt"))
    monkeypatch.setattr(store, "_connect", lambda *_: pytest.fail("unchanged store was opened"))
    if codex.zstd is not None:
        monkeypatch.setattr(codex.zstd, "open", lambda *_: pytest.fail("unchanged archive was opened"))

    for _ in range(3):
        heartbeat, elapsed = collect(config, state, logger)
        assert heartbeat["errors"] == []
        assert heartbeat["run_counts"] == warm["run_counts"]
        assert set(heartbeat["source_ms"]) == {
            "claude", "codex", "opencode", "jobs", "orchestrator", "limits", "store", "snapshot",
        }
        written = json.loads((config.data / "agents-B.json").read_bytes())
        assert written["heartbeats"]["B"] == heartbeat
        print(f"steady={elapsed:.1f} ms warm={warm_ms:.1f} ms "
              f"db={config.opencode_db.stat().st_size:,} bytes "
              f"zst={20 if codex.zstd is not None else 0} source_ms={heartbeat['source_ms']}")
        assert elapsed < 200, heartbeat["source_ms"]
