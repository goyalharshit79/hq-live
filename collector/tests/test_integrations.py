import io
import json
import os
import sqlite3
from concurrent.futures import ThreadPoolExecutor
from datetime import timedelta
from threading import Barrier
from types import SimpleNamespace

import pytest

from hqlive.cli import collect
from hqlive.sources import codex, opencode
from hqlive.state import State, binary_open
from hqlive.util import atomic_json, iso_local, local_time

from test_collector import by_id, collect_snapshot, config, jsonl, records, stamp, write_json  # noqa: F401


def test_scan_rolls_back_after_mid_read_failure(config):
    path = config.data / "test.jsonl"
    jsonl(path, [1])
    state = State(config)

    def parse(aggregate, raw):
        aggregate.setdefault("values", []).append(json.loads(raw))

    first = state.scan(path, path.stat(), "test", parse, binary_open)
    checkpoint = state.offsets[str(path)].copy()
    jsonl(path, [2, 3])

    class FailingStream(io.BytesIO):
        def readline(self, size):
            if self.tell() > checkpoint["offset"]:
                raise OSError
            return super().readline(size)

    with pytest.raises(OSError):
        state.scan(path, path.stat(), "test", parse, lambda _: FailingStream(path.read_bytes()))
    assert first["values"] == [1]
    assert state.offsets[str(path)] == checkpoint
    assert state.scan(path, path.stat(), "test", parse, binary_open)["values"] == [1, 2, 3]


@pytest.mark.parametrize("same_head", [False, True])
def test_scan_rebuilds_rewrite_that_grows_past_offset(config, same_head):
    path = config.data / "test.jsonl"
    stable = json.dumps("x" * 4096).encode() + b"\n" if same_head else b""
    jsonl(path, [], trailing=stable + b"1\n2\n")
    state = State(config)

    def parse(aggregate, raw):
        value = json.loads(raw)
        if isinstance(value, int):
            aggregate["total"] = aggregate.get("total", 0) + value

    assert state.scan(path, path.stat(), "test", parse, binary_open)["total"] == 3
    state.save()
    before = path.stat()
    path.write_bytes(stable + b"7\n8\n9\n")
    assert path.stat().st_ino == before.st_ino
    assert path.stat().st_size > before.st_size
    assert State(config).scan(path, path.stat(), "test", parse, binary_open)["total"] == 24


def test_state_prunes_expired_runs_and_vanished_metadata(config):
    old = config.claude_home / "projects" / "p" / "s" / "subagents" / "agent-a.jsonl"
    old_sidecar = old.with_suffix(".meta.json")
    gone_sidecar = old.with_name("agent-b.meta.json")
    gone_pid = config.claude_home / "sessions" / "42.json"
    live_pid = gone_pid.with_name("43.json")
    jsonl(old, [1])
    state = State(config)
    cutoff = local_time() - timedelta(days=config.history_days)
    earlier = (cutoff - timedelta(days=1)).timestamp()
    os.utime(old, (earlier, earlier))
    state.scan(old, old.stat(), "claude", lambda *_: None, binary_open)
    for path in (old_sidecar, gone_sidecar, gone_pid, live_pid):
        write_json(path, {})
        state.cached(path, lambda _: {}, owner=str(old) if path == old_sidecar else None)
    gone_sidecar.unlink()
    gone_pid.unlink()
    state.save()
    state = State(config)
    state.prune(int(cutoff.timestamp() * 10**9))
    state.save()
    state = State(config)
    assert not state.runs and not state.offsets
    assert set(state.metadata) == {str(live_pid)}


class ZstdError(Exception):
    pass


@pytest.mark.parametrize("failure", [EOFError, ZstdError])
def test_bad_codex_archive_does_not_drop_other_runs_or_limits(config, monkeypatch, failure):
    root = config.codex_home / "sessions" / "2026" / "01" / "02"
    meta, _, _, _, count, *_ = records("codex.jsonl")
    stamp([meta, count], local_time())
    jsonl(root / "rollout-ok.jsonl", [meta, count])
    jsonl(root / "rollout-bad.jsonl.zst", [])

    opened = []

    def damaged(path):
        opened.append(path)
        raise failure("sensitive")

    monkeypatch.setattr(codex, "zstd", SimpleNamespace(open=damaged, ZstdError=ZstdError))
    state = State(config)
    collect(config, state)
    heartbeat, _ = collect(config, state)
    assert len(opened) == 1
    snapshot = json.loads((config.data / "agents.json").read_bytes())
    assert heartbeat["sources"]["codex"].startswith("error:")
    assert heartbeat["damaged_zst"] == 1
    assert heartbeat["run_counts"]["codex"] == 1
    assert snapshot["limits"]["codex"]["primary"]["used_pct"] == 12
    log = (config.data / "logs" / "collector-local.log").read_text(encoding="utf-8")
    assert "rollout-bad.jsonl.zst" in log and failure.__name__ in log
    assert "sensitive" not in log


def test_codex_archive_cache_and_companion_title(config, monkeypatch):
    path = config.codex_home / "sessions" / "2026" / "01" / "02" / "rollout-test.jsonl.zst"
    rows = records("codex.jsonl")
    stamp(rows, local_time())
    rows[3]["payload"]["message"] = "  Codex Companion Task:  Inspect logs  "
    jsonl(path, rows)
    opened = []

    def open_archive(path):
        opened.append(path)
        return binary_open(path)

    monkeypatch.setattr(codex, "zstd", SimpleNamespace(open=open_archive))
    run_id = "codex:local:" + rows[0]["payload"]["id"]
    for _ in range(2):
        run = by_id(collect_snapshot(config))[run_id]
        assert run["title"] == "Inspect logs"
        assert run["task_excerpt"] == "Codex Companion Task: Inspect logs"
    assert opened == [path]
    rows[3]["payload"]["message"] = "Codex Companion Task:  Recheck the collector"
    jsonl(path, rows, mode="wb")
    assert by_id(collect_snapshot(config))[run_id]["title"] == "Recheck the collector"
    assert opened == [path, path]


def test_limits_choose_by_window_not_by_file(config):
    now = local_time()
    old = iso_local((now - timedelta(minutes=4)).timestamp())
    recent = iso_local((now - timedelta(minutes=1)).timestamp())
    write_json(config.data / "limits.json", {
        "captured_at": recent,
        "five_hour": {"used_percentage": 41, "captured_at": recent},
        "seven_day": {"used_percentage": 12, "captured_at": old},
    })
    write_json(config.claude_desktop_data / "demo" / "plan-usage-history.json", {
        "samples": [{"t": int((now - timedelta(minutes=3)).timestamp() * 1000), "u": {"fh": 34, "sd": 13}}],
    })
    limits = collect_snapshot(config)["limits"]["claude"]
    assert limits["five_hour"]["used_pct"] == 41
    assert limits["five_hour"]["captured_at"] == recent
    assert limits["seven_day"]["used_pct"] == 13
    assert old < limits["seven_day"]["captured_at"] < recent


def test_claude_quota_keeps_last_reported_window_until_replaced(config):
    now = local_time()
    old = iso_local((now - timedelta(hours=3)).timestamp())
    recent = iso_local((now - timedelta(minutes=1)).timestamp())
    statusline_path = config.data / "limits.json"
    write_json(statusline_path, {
        "five_hour": {"used_percentage": 86, "captured_at": old},
        "seven_day": {"used_percentage": 25, "captured_at": old},
    })
    snapshot = collect_snapshot(config)
    claude_limits = snapshot["limits"]["claude"]
    assert claude_limits["five_hour"]["used_pct"] == 86
    assert claude_limits["seven_day"]["used_pct"] == 25
    assert claude_limits["seven_day"]["captured_at"] == old

    write_json(statusline_path, {
        "five_hour": {"used_percentage": 0, "captured_at": recent,
                      "resets_at": (now + timedelta(hours=5)).isoformat()},
        "seven_day": {"used_percentage": 25, "captured_at": old},
    })
    snapshot = collect_snapshot(config)
    claude_limits = snapshot["limits"]["claude"]
    assert claude_limits["five_hour"]["used_pct"] == 0
    assert claude_limits["seven_day"]["used_pct"] == 25
    assert claude_limits["seven_day"]["captured_at"] == old


@pytest.mark.parametrize("schema", ["legacy-indexed", "legacy-session-index", "v2"])
def test_opencode_uses_readonly_incremental_messages_and_daily_usage(config, monkeypatch, schema):
    now = local_time()
    today = int(now.timestamp() * 1000)
    yesterday = today - 86_400_000
    v2 = schema == "v2"
    table, message = ("session_v2", "session_message") if v2 else ("session", "message")
    db = sqlite3.connect(config.opencode_db)
    db.execute("PRAGMA journal_mode=WAL")
    db.executescript(f"""
        CREATE TABLE {table}(id TEXT PRIMARY KEY, parent_id TEXT, directory TEXT, title TEXT, model TEXT,
                             time_created INTEGER, time_updated INTEGER);
        CREATE TABLE {message}(id TEXT PRIMARY KEY, session_id TEXT, time_created INTEGER,
                               time_updated INTEGER, data TEXT{', type TEXT' if v2 else ''});
        CREATE INDEX by_session ON {message}(session_id,time_created);
    """)
    if schema == "legacy-indexed":
        db.execute(f"CREATE INDEX by_update ON {message}(time_updated)")
    if not v2:
        db.executescript("""CREATE TABLE part(session_id TEXT, data TEXT);
                            CREATE INDEX part_session ON part(session_id);""")
        db.executemany("INSERT INTO part VALUES ('s', ?)", [('{"type":"tool"}',), ('{"type":"text"}',)])

    def message_data(created, used, completed=None, error=None):
        data = {"time": {"created": created, "completed": completed}, "modelID": "demo",
                "providerID": "test", "cost": used / 100,
                "tokens": {"input": used, "output": 2, "reasoning": 1, "cache": {"read": 3, "write": 4}}}
        if not v2:
            data["role"] = "assistant"
        if error:
            data["error"] = {"name": error}
        return json.dumps(data)

    # A "name | title" session with no parent stays a root session (no job-prefix override).
    db.execute(f"INSERT INTO {table} VALUES (?, ?, ?, ?, ?, ?, ?)",
               ("s", None, r"C:\Workspace\sample-app", "task-demo | Session", '{"id":"fallback"}', yesterday, today))
    db.execute(f"INSERT INTO {message}(id, session_id, time_created, time_updated, data) VALUES (?, ?, ?, ?, ?)",
               ("first", "s", yesterday, yesterday, message_data(yesterday, 4, yesterday)))
    db.execute(f"INSERT INTO {message}(id, session_id, time_created, time_updated, data) VALUES (?, ?, ?, ?, ?)",
               ("second", "s", today, today, message_data(today, 5)))
    if v2:
        db.execute(f"UPDATE {message} SET type = 'assistant'")
    db.commit()

    connections = []
    connect = sqlite3.connect

    def checked(database, *args, **kwargs):
        if isinstance(database, str):
            connections.append(database)
            assert database.endswith("?mode=ro") and kwargs == {"uri": True, "timeout": 2}
            source = connect(database, *args, **kwargs)
            with pytest.raises(sqlite3.OperationalError, match="readonly"):
                source.execute("CREATE TABLE invalid(id INTEGER)")
            return source
        return connect(database, *args, **kwargs)

    monkeypatch.setattr(opencode.sqlite3, "connect", checked)
    result = collect_snapshot(config)
    run = by_id(result)["opencode:local:s"]
    assert (run["status"], run["parent_id"], run["tool_calls"]) == (
        "running", None, 0 if v2 else 1)
    assert run["kind"] == "session" and run["cost_source"] == "source"
    assert run["cost_usd"] == pytest.approx(0.09)
    assert collect_snapshot(config)["totals"] == result["totals"] and len(connections) == 1
    db.execute(f"UPDATE {message} SET data = ?, time_updated = ? WHERE id = 'second'",
               (message_data(today, 9, today, "DemoError"), today + 1))
    db.commit()
    updated = collect_snapshot(config)
    run = by_id(updated)["opencode:local:s"]
    assert (run["status"], run["status_detail"], run["tokens"]["total"]) == ("failed", "error: DemoError", 31)
    assert len(connections) == 2
    db.close()
    with connect(config.data / "usage.sqlite") as usage:
        assert usage.execute("SELECT day,input,total FROM usage_daily ORDER BY day").fetchall() == [
            ((now - timedelta(days=1)).date().isoformat(), 4, 13), (now.date().isoformat(), 9, 18)]


def make_opencode_db(db, now):
    db.executescript("""
        CREATE TABLE session(id TEXT PRIMARY KEY, time_created INTEGER, time_updated INTEGER);
        CREATE TABLE message(id TEXT PRIMARY KEY, session_id TEXT, time_created INTEGER,
                             time_updated INTEGER, data TEXT);
        CREATE INDEX by_session ON message(session_id, time_created);
    """)
    old = now - 30 * 60 * 1000
    db.executemany("INSERT INTO session VALUES (?, ?, ?)", [("old", old, old), ("active", now, now)])


def insert_opencode_message(db, msg_id, session, created, used, error=None):
    data = {"role": "assistant", "time": {"created": created, "completed": created},
            "tokens": {"input": used}, "error": {"name": error}}
    db.execute("INSERT INTO message VALUES (?, ?, ?, ?, ?)", (msg_id, session, created, created, json.dumps(data)))


@pytest.mark.parametrize("index", [None, "time_created", "time_updated"])
def test_opencode_finds_message_updates_without_session_updates(config, index):
    now = int(local_time().timestamp() * 1000)
    with sqlite3.connect(config.opencode_db) as db:
        make_opencode_db(db, now)
        if index:
            db.execute(f"CREATE INDEX global_message_time ON message({index})")
        insert_opencode_message(db, "changed", "old", now - 120_000, 4)
        insert_opencode_message(db, "latest", "old", now - 60_000, 5)
        insert_opencode_message(db, "advances-watermark", "active", now, 3)
    assert by_id(collect_snapshot(config))["opencode:local:old"]["tokens"]["input"] == 9
    with sqlite3.connect(config.opencode_db) as db:
        db.execute("UPDATE message SET time_updated = ?, data = json_set(data, '$.tokens.input', 10) WHERE id = ?",
                   (now + 1, "changed"))
    assert by_id(collect_snapshot(config))["opencode:local:old"]["tokens"]["input"] == 15


@pytest.mark.parametrize("touched", [False, True])
def test_opencode_deleted_messages_do_not_keep_sessions_failed(config, touched):
    now = int(local_time().timestamp() * 1000)
    old = now - 30 * 60 * 1000
    with sqlite3.connect(config.opencode_db) as db:
        make_opencode_db(db, now)
        insert_opencode_message(db, "survives", "old", old, 4)
        insert_opencode_message(db, "deleted-first", "old", old + 1, 5, "EarlierError")
        insert_opencode_message(db, "deleted-latest", "old", old + 2, 6, "LatestError")
        insert_opencode_message(db, "advances-watermark", "active", now, 3)
    initial = collect_snapshot(config)
    assert by_id(initial)["opencode:local:old"]["status"] == "failed"
    with sqlite3.connect(config.opencode_db) as db:
        if touched:
            db.execute("UPDATE session SET time_updated = ? WHERE id = 'old'", (now,))
        db.execute("DELETE FROM message WHERE id LIKE 'deleted-%'")
    for _ in range(2):
        updated = collect_snapshot(config)
        run = by_id(updated)["opencode:local:old"]
        assert (run["status"], run["tokens"]["input"]) == ("done", 4)
        assert updated["totals"] == initial["totals"]


def test_atomic_json_uses_independent_staging_and_cleans_up(config, monkeypatch):
    target = config.data / "agents.json"
    paths = []
    barrier = Barrier(2)

    def reject(staging, destination):
        assert destination == target
        paths.append(staging)
        barrier.wait(timeout=5)
        assert paths[0] != paths[1]
        assert json.loads(staging.read_bytes()) in (1, 2)
        raise OSError("test replacement failure")

    def write(value):
        with pytest.raises(OSError, match="test replacement failure"):
            atomic_json(target, value)

    monkeypatch.setattr(os, "replace", reject)
    with ThreadPoolExecutor(max_workers=2) as pool:
        list(pool.map(write, (1, 2)))
    assert len(paths) == 2 and not any(path.exists() for path in paths)
