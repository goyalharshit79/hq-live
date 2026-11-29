
import io
import json
import os
import sqlite3
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor
from dataclasses import replace
from datetime import timedelta
from pathlib import Path
from threading import Barrier
from types import SimpleNamespace

import pytest

from hqlive import merge, pull
from hqlive.cli import collect, main
from hqlive.sources import codex, jobs, opencode
from hqlive.state import State, binary_open
from hqlive.util import atomic_json, iso_local, local_time

from test_collector import by_id, collect_snapshot, config, jsonl, records, stamp, write_json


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
    snapshot = json.loads((config.data / "agents-A.json").read_bytes())
    assert heartbeat["sources"]["codex"].startswith("error:")
    assert heartbeat["damaged_zst"] == 1
    assert heartbeat["run_counts"]["codex"] == 1
    assert snapshot["limits"]["codex"]["primary"]["used_pct"] == 12
    log = (config.data / "logs" / "collector-A.log").read_text(encoding="utf-8")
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
    run_id = "codex:A:" + rows[0]["payload"]["id"]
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
    claude = snapshot["limits"]["claude"]
    assert claude["five_hour"]["used_pct"] == 86
    assert claude["seven_day"]["used_pct"] == 25
    assert claude["seven_day"]["captured_at"] == old

    write_json(statusline_path, {
        "five_hour": {"used_percentage": 0, "captured_at": recent,
                      "resets_at": (now + timedelta(hours=5)).isoformat()},
        "seven_day": {"used_percentage": 25, "captured_at": old},
    })
    snapshot = collect_snapshot(config)
    claude = snapshot["limits"]["claude"]
    assert claude["five_hour"]["used_pct"] == 0
    assert claude["seven_day"]["used_pct"] == 25
    assert claude["seven_day"]["captured_at"] == old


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

    db.execute(f"INSERT INTO {table} VALUES (?, ?, ?, ?, ?, ?, ?)",
               ("s", None, r"E:\Demo\Core", "orch-demo | Session", '{"id":"fallback"}', yesterday, today))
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
    run = by_id(result)["opencode:A:s"]
    assert (run["status"], run["parent_id"], run["tool_calls"]) == (
        "running", "orchestrator:A:orch-demo", 0 if v2 else 1)
    assert run["kind"] == "session" and run["cost_source"] == "source"
    assert run["cost_usd"] == pytest.approx(0.09)
    assert collect_snapshot(config)["totals"] == result["totals"] and len(connections) == 1
    db.execute(f"UPDATE {message} SET data = ?, time_updated = ? WHERE id = 'second'",
               (message_data(today, 9, today, "DemoError"), today + 1))
    db.commit()
    updated = collect_snapshot(config)
    run = by_id(updated)["opencode:A:s"]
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
    assert by_id(collect_snapshot(config))["opencode:A:old"]["tokens"]["input"] == 9
    with sqlite3.connect(config.opencode_db) as db:
        db.execute("UPDATE message SET time_updated = ?, data = json_set(data, '$.tokens.input', 10) WHERE id = ?",
                   (now + 1, "changed"))
    assert by_id(collect_snapshot(config))["opencode:A:old"]["tokens"]["input"] == 15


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
    assert by_id(initial)["opencode:A:old"]["status"] == "failed"
    with sqlite3.connect(config.opencode_db) as db:
        if touched:
            db.execute("UPDATE session SET time_updated = ? WHERE id = 'old'", (now,))
        db.execute("DELETE FROM message WHERE id LIKE 'deleted-%'")
    for _ in range(2):
        updated = collect_snapshot(config)
        run = by_id(updated)["opencode:A:old"]
        assert (run["status"], run["tokens"]["input"]) == ("done", 4)
        assert updated["totals"] == initial["totals"]


def test_jobs_status_and_mtime_cache(config, monkeypatch):
    now = local_time()
    started = (now - timedelta(minutes=3)).strftime("%Y-%m-%d %H:%M:%S")
    ended = now.strftime("%Y-%m-%d %H:%M:%S")
    cases = [
        ("active", 42, None, None, ("running", "busy")),
        ("dead", 41, None, None, ("failed", "dead")),
        ("unstarted", None, None, None, ("failed", "failed to start")),
        ("exit-three", 42, 3, ended, ("failed", "exit 3")),
        ("orch-20261125010101", 42, 0, ended, ("done", "exit 0")),
    ]
    for name, pid, code, end, _ in cases:
        path = config.jobs_dir / name / "meta.json"
        write_json(path, dict(name=name, pid=pid, exitCode=code, end=end, start=started,
                              workdir=r"E:\Demo\Core", command="python -V"))
        (path.parent / "out.log").write_text("z" * 1050, encoding="utf-8")
    brief = config.orchestrator_home / "briefs" / "orch-20261125010101.md"
    brief.parent.mkdir(parents=True)
    brief.write_text("Example", encoding="utf-8")
    monkeypatch.setattr(jobs, "pid_alive", lambda pid: pid == 42)
    for attempt in range(2):
        result = by_id(collect_snapshot(config))
        for name, _, _, _, expected in cases:
            tool = "orchestrator" if name.startswith("orch-") else "job"
            run = result[f"{tool}:A:{name}"]
            assert (run["status"], run["status_detail"]) == expected
            assert run["kind"] == "job"
            assert run["task_excerpt"] == ("Example" if tool == "orchestrator" else "python -V")
            assert run["report_excerpt"] == ("z" * 1000 if expected[0] == "failed" else "")
        if not attempt:
            monkeypatch.setattr(jobs, "_meta", lambda _: pytest.fail("unchanged meta was opened"))


def test_worker_job_parent(config):
    config = replace(config, machine="B")
    path = config.jobs_dir / "build" / "meta.json"
    write_json(path, {"name": "build", "parent": "claude:A:launch",
                      "start": local_time().isoformat(), "exitCode": 0})
    state = State(config)
    state.cached(path, lambda _: {"name": "build", "command": "", "exitCode": 0}, max_age=True)
    state.save()

    heartbeat, _ = collect(config)
    assert heartbeat["errors"] == []
    result = json.loads((config.data / "agents-B.json").read_bytes())
    assert by_id(result)["job:B:build"]["parent_id"] == "claude:A:launch"


@pytest.mark.parametrize("exit_code", [0, 3])
def test_worker_orchestrator_job_dispatch_children(config, monkeypatch, exit_code):
    path = config.jobs_dir / "orch-demo" / "meta.json"
    write_json(path, {"exitCode": exit_code, "start": local_time().isoformat()})
    (path.parent / "out.log").write_text(
        "t123 dispatched to codex\nt123 dispatched to codex\n" + "x" * 8192 + "\nt124 dispatched\n",
        encoding="utf-8")
    for attempt in range(2):
        runs = by_id(collect_snapshot(config))
        run = runs["orchestrator:A:orch-demo"]
        assert run["children"] == ["orchestrator:A:t123"]
        assert run["report_excerpt"].endswith("t124 dispatched") == (exit_code != 0)
        if not attempt:
            monkeypatch.setattr(jobs, "_orch_log", lambda *args, **kwargs: pytest.fail("unchanged log was opened"))


@pytest.mark.parametrize("agent", ["codex", "claude"])
def test_orchestrator_worker_child_and_claude_session_parent(config, agent):
    path = config.orchestrator_home / "runs" / "t123" / "meta.json"
    write_json(path, {"agent": agent, "session_id": "worker-session", "claude_session": "launch",
                      "created": local_time().isoformat()})
    state = State(config)
    state.cached(path, lambda _: {"agent": agent}, max_age=True)
    state.save()

    runs = by_id(collect_snapshot(config))
    assert runs["orchestrator:A:t123"]["children"] == [f"{agent}:A:worker-session"]
    assert runs["orchestrator:A:t123"]["parent_id"] == "claude:A:launch"


def test_orchestrator_metadata_mapping(config):
    now = local_time()
    root = config.orchestrator_home / "runs"
    write_json(root / "parent" / "meta.json", {
        "id": "parent", "agent": "codex", "cwd": r"E:\Demo", "status": "running",
        "created": (now - timedelta(minutes=5)).isoformat(), "updated": now.isoformat(),
    })
    write_json(root / "child" / "meta.json", {
        "id": "child", "parent": "parent", "claude_session": "launch", "agent": "claude", "title": "Fixture",
        "cwd": r"E:\Demo\Core", "status": "done", "model": "demo", "effort": "medium",
        "started": (now - timedelta(minutes=2)).isoformat(), "updated": now.isoformat(),
        "finished": now.isoformat(), "duration_s": 120, "tokens": {"in": 5, "out": 8, "cached": 3}, "cost_usd": 0.02,
    })
    runs = by_id(collect_snapshot(config))
    child = runs["orchestrator:A:child"]
    assert (child["tool"], child["kind"], child["status"], child["project"]) == ("orchestrator", "task", "done", "HQ")
    assert (child["model"], child["effort"], child["tokens"]["total"], child["duration_s"]) == ("demo", "medium", 16, 120)
    assert child["parent_id"] == "orchestrator:A:parent"
    assert runs["orchestrator:A:parent"]["children"] == [child["id"]]


def test_pull_offline_recovery_and_combined_totals(config, monkeypatch):
    now = local_time().replace(hour=12, minute=0, second=0)
    monkeypatch.setattr(merge, "local_time", lambda value=None: now if value is None else local_time(value))
    monkeypatch.setattr(pull, "local_time", lambda value=None: now if value is None else local_time(value))

    def make_snapshot_for(machine, parent, amounts):
        source = replace(config, machine=machine, data=parent, codex_home=parent / "codex")
        meta, _, _, _, count, *_ = records("codex.jsonl")
        path = source.codex_home / "sessions" / "2026" / "01" / "02" / "rollout-usage.jsonl"
        stamp([meta, count], now)
        count["payload"]["info"]["total_token_usage"] = {"input_tokens": amounts}
        jsonl(path, [meta, count])
        collect(source)
        return json.loads((parent / f"agents-{machine}.json").read_bytes())

    local = make_snapshot_for("A", config.data, 10)
    remote = make_snapshot_for("B", config.data / "worker", 20)
    assert remote["usage_daily_recent"][0]["total"] == 20
    assert remote["usage_daily_recent"][0]["machine"] == "B"
    remote["limits"]["codex"]["as_of"] = (now + timedelta(seconds=1)).isoformat()
    remote["heartbeats"]["B"]["last_pass"] = now.isoformat()
    remote["generated_at"] = now.isoformat()
    local["limits"]["claude"] = {"source": "statusline"}
    remote["limits"]["claude"] = {"source": "desktop"}
    write_json(config.data / "agents-A.json", local)

    outcomes = [
        subprocess.TimeoutExpired("scp", 15), remote, {"schema": 2},
        FileNotFoundError(), dict(remote, generated_at=(now + timedelta(minutes=2)).isoformat()),
    ]

    def scp(args, **kwargs):
        assert args[:-1] == ["scp", "-B", "-o", "BatchMode=yes", "-o", "ConnectTimeout=5",
                              "worker:D:/HQ/live/agents-B.json"]
        assert kwargs["timeout"] == 15 and kwargs["check"]
        staging = Path(args[-1])
        assert staging.parent == config.data / "pulled" and staging.match("agents-B.json.*.tmp")
        outcome = outcomes.pop(0)
        if isinstance(outcome, Exception):
            raise outcome
        write_json(Path(args[-1]), outcome)

    monkeypatch.setattr(pull.subprocess, "run", scp)
    assert main(["pull", "--data", str(config.data)]) == 0
    empty = json.loads((config.data / "agents.json").read_bytes())
    assert empty["machines"]["B"]["offline_since"] and not empty["machines"]["B"]["online"]
    assert pull.pull(config)["collector_ok"]
    merged = merge.merge(config)
    assert merged["totals"]["today"]["by_tool"]["codex"]["total"] == 30
    assert merged["totals"]["last_7d"]["by_tool"]["codex"]["total"] == 30
    assert merged["limits"]["codex"]["machine"] == "B"
    assert merged["limits"]["claude"]["source"] == "statusline"
    assert set(merged["heartbeats"]) == {"A", "B"}
    assert len(by_id(merged)) == 2

    now += timedelta(minutes=2)
    stale = pull.pull(config)
    assert stale["stale"] and not stale["online"] and not stale["collector_ok"] and stale["offline_since"]
    next_failure = pull.pull(config)
    assert next_failure["offline_since"] == stale["offline_since"]
    published = config.data / "agents.json"
    replace_json = os.replace

    def check_atomic(source, target):
        assert target == published
        previous = json.loads(target.read_bytes())
        pending = json.loads(source.read_bytes())
        assert previous["machines"]["B"]["online"]
        assert pending["machines"]["B"] == next_failure
        replace_json(source, target)

    with monkeypatch.context() as scoped:
        scoped.setattr(os, "replace", check_atomic)
        stale_snapshot = merge.merge(config)
    assert stale_snapshot["totals"] == merged["totals"]
    assert by_id(stale_snapshot) == by_id(merged)
    assert json.loads(pull.snapshot_path(config).read_bytes()) == remote

    recovered = pull.pull(config)
    assert recovered["online"] and not recovered["stale"] and recovered["offline_since"] is None
    assert merge.merge(config)["totals"] == merged["totals"]
    assert not list(config.data.glob("agents.json.*.tmp"))
    assert not list((config.data / "pulled").glob("agents-B.json.*.tmp"))


@pytest.mark.parametrize("mutation", [
    {"machine": "A"}, {"heartbeats": {"A": {}}}, {"heartbeats": []}, {"heartbeats": {"B": []}},
    {"running": {}}, {"running": [None]}, {"running": [{"machine": "A"}]},
    {"recent_finished": [1]}, {"totals": []}, {"limits": None}, {"usage_daily_recent": {}},
])
def test_pull_rejects_invalid_worker_snapshot(config, monkeypatch, mutation):
    good = {"schema": 1, "heartbeats": {"B": {}}, "running": [], "recent_finished": [],
            "usage_daily_recent": []}
    snapshots = iter((good, dict(good, **mutation), good))

    def scp(args, **kwargs):
        write_json(Path(args[-1]), next(snapshots))

    monkeypatch.setattr(pull.subprocess, "run", scp)
    assert pull.pull(config)["online"]
    cached = pull.snapshot_path(config).read_bytes()
    failed = pull.pull(config)
    assert failed["stale"] and not failed["online"]
    assert pull.snapshot_path(config).read_bytes() == cached
    assert merge.merge(config)["heartbeats"]["A"]["errors"] == ["pull: ValueError"]
    assert pull.pull(config)["online"]
    assert "A" not in merge.merge(config)["heartbeats"]


def test_concurrent_pulls_use_independent_staging(config, monkeypatch):
    barrier = Barrier(2)
    paths = []

    def scp(args, **kwargs):
        staging = Path(args[-1])
        paths.append(staging)
        write_json(staging, {"schema": 1, "heartbeats": {"B": {}}, "running": [],
                             "recent_finished": [], "usage_daily_recent": []})
        barrier.wait(timeout=5)
        assert paths[0] != paths[1]

    monkeypatch.setattr(pull.subprocess, "run", scp)
    with ThreadPoolExecutor(max_workers=2) as pool:
        assert all(state["online"] for state in pool.map(pull.pull, (config, config)))
    assert not any(path.exists() for path in paths)


@pytest.mark.parametrize("operation", ["pull", "merge"])
def test_publication_waits_for_other_process(config, operation):
    script = """
import sys
from pathlib import Path
from hqlive import merge, pull
from hqlive.config import Config
from hqlive.util import atomic_json

def scp(args, **kwargs):
    atomic_json(Path(args[-1]), {'schema': 1, 'heartbeats': {'B': {}}, 'running': [],
                                'recent_finished': [], 'usage_daily_recent': []})
    print('ready', flush=True)

config = Config(Path(sys.argv[1]))
if sys.argv[2] == 'pull':
    pull.subprocess.run = scp
    assert pull.pull(config)['online']
else:
    print('ready', flush=True)
    merge.merge(config)
"""
    env = dict(os.environ, PYTHONPATH=str(Path(pull.__file__).resolve().parents[1]))
    target = pull.snapshot_path(config) if operation == "pull" else config.data / "agents.json"
    with pull.publication_lock(config):
        child = subprocess.Popen([sys.executable, "-c", script, str(config.data), operation],
                                 env=env, stdout=subprocess.PIPE, text=True)
        try:
            assert child.stdout.readline().strip() == "ready"
            with pytest.raises(subprocess.TimeoutExpired):
                child.wait(timeout=0.2)
            assert not target.exists()
        except BaseException:
            child.kill()
            child.communicate(timeout=5)
            raise
    with child:
        try:
            assert child.wait(timeout=10) == 0
        finally:
            if child.poll() is None:
                child.kill()
    assert target.exists()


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


def test_worker_exports_only_today_and_yesterday(config):
    config = replace(config, machine="B")
    now = local_time()
    meta, _, _, _, count, *_ = records("codex.jsonl")
    rollout = config.codex_home / "sessions" / "2026" / "01" / "02" / "rollout-days.jsonl"
    jsonl(rollout, [dict(meta, timestamp=(now - timedelta(days=2)).isoformat())])
    for days, cumulative in ((2, 1), (1, 3), (0, 7)):
        payload = dict(count["payload"], info={"total_token_usage": {"input_tokens": cumulative}})
        jsonl(rollout, [dict(count, timestamp=(now - timedelta(days=days)).isoformat(), payload=payload)])
    collect(config)
    worker = json.loads((config.data / "agents-B.json").read_bytes())
    assert {row["day"]: row["total"] for row in worker["usage_daily_recent"]} == {
        (now - timedelta(days=1)).date().isoformat(): 2,
        now.date().isoformat(): 4,
    }
    assert worker["totals"]["last_7d"]["by_tool"]["codex"]["total"] == 7
