import json
import os
import sqlite3
from copy import deepcopy
from datetime import timedelta
from pathlib import Path

import pytest

from hqlive import pull, snapshot
from hqlive.cli import collect, main
from hqlive.config import Config
from hqlive.models import tokens
from hqlive.prices import Prices
from hqlive.projects import Projects
from hqlive.sources import claude, codex
from hqlive.util import iso_local, local_time

FIXTURES = Path(__file__).with_name("fixtures")


def records(name):
    return [json.loads(line) for line in (FIXTURES / name).read_text(encoding="utf-8").splitlines()]


def jsonl(path, rows, *, mode="ab", trailing=b""):
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open(mode) as stream:
        for row in rows:
            stream.write(json.dumps(row).encode() + b"\n")
        stream.write(trailing)


def write_json(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data), encoding="utf-8")


def stamp(rows, when, key="timestamp"):
    for row in rows:
        row[key] = when.isoformat()


@pytest.fixture
def config(tmp_path):
    project_file = tmp_path / "projects.json"
    write_json(project_file, {"projects": [
        {"name": "Demo", "path": r"E:\Demo"},
        {"name": "HQ", "path": r"e:\demo\core"},
    ]})
    return Config(tmp_path / "data", hub_projects_json=project_file,
                  claude_home=tmp_path / "claude", codex_home=tmp_path / "codex",
                  opencode_db=tmp_path / "opencode.db", jobs_dir=tmp_path / "jobs",
                  orchestrator_home=tmp_path / "orchestrator",
                  claude_desktop_data=tmp_path / "desktop")


def collect_snapshot(config):
    heartbeat, _ = collect(config)
    assert heartbeat["errors"] == []
    return json.loads((config.data / "agents-A.json").read_bytes())


def by_id(data):
    return {run["id"]: run for run in data["running"] + data["recent_finished"]}


def claude_paths(config, human):
    session = human["sessionId"]
    directory = config.claude_home / "projects" / "encoded-cwd"
    parent = directory / f"{session}.jsonl"
    notice = records("claude.jsonl")[-1]["attachment"]["prompt"]
    agent = notice.split("<task-id>")[1].split("</task-id>")[0]
    child = directory / session / "subagents" / f"agent-{agent}.jsonl"
    parent_id = f"claude:A:{session}"
    return parent, child, parent_id, f"{parent_id}/agent-{agent}"


@pytest.mark.parametrize("status,expected", [("completed", "done"), ("failed", "failed"), ("killed", "failed")])
def test_claude_link_dedupe_and_notification(config, status, expected):
    human, call, answer, notice = records("claude.jsonl")
    child_line, = records("claude-subagent.jsonl")
    parent, child, parent_id, child_id = claude_paths(config, human)
    human["message"]["content"] = "  " + "a" * 600 + "\n"
    task = "s" * 550
    report = "r" * 1200
    call["message"]["content"][0]["input"]["prompt"] = "\n" + task + "  "
    answer["message"]["usage"] = call["message"]["usage"]
    notice["attachment"]["prompt"] = (notice["attachment"]["prompt"]
                                       .replace("completed", status)
                                       .replace("Synthetic result", report))
    stamp([human, call, answer, notice, child_line], local_time())
    jsonl(parent, [human, call, call, answer, notice])
    jsonl(child, [child_line])
    write_json(child.with_suffix(".meta.json"), records("claude-subagent.meta.json")[0])
    data = by_id(collect_snapshot(config))
    main_run = data[parent_id]
    sub = data[child_id]
    amounts = call["message"]["usage"]
    assert main_run["tokens"] == tokens(
        amounts["input_tokens"], amounts["output_tokens"], amounts["cache_read_input_tokens"],
        amounts["cache_creation_input_tokens"],
        amounts.get("output_tokens_details", {}).get("thinking_tokens", 0))
    assert main_run["project"] == "HQ"
    assert main_run["title"] == "a" * 80
    assert main_run["task_excerpt"] == "a" * 500
    assert main_run["tool_calls"] == 1
    assert main_run["children"] == [child_id]
    assert sub["parent_id"] == parent_id
    assert sub["title"] == "Synthetic agent"
    assert (sub["status"], sub["status_detail"]) == (expected, status)
    assert sub["task_excerpt"] == task[:500]
    assert sub["report_excerpt"] == report[:1000]


def test_claude_keeps_last_real_model_across_placeholder_messages(config):
    human, call, answer, _ = records("claude.jsonl")
    parent, child, parent_id, child_id = claude_paths(config, human)
    child_line, = records("claude-subagent.jsonl")
    metadata, = records("claude-subagent.meta.json")
    stamp([human, call, answer, child_line], local_time())
    call["message"]["model"] = "claude-haiku-demo"
    answer["message"]["model"] = "claude-sonnet-demo"
    child_line["message"]["model"] = "<placeholder>"
    metadata["model"] = "<synthetic>"
    jsonl(parent, [human, call, answer])
    jsonl(child, [child_line])
    write_json(child.with_suffix(".meta.json"), metadata)
    collect_snapshot(config)

    answer["message"]["model"] = "<synthetic>"
    child_line["message"]["model"] = "<another-placeholder>"
    jsonl(parent, [answer, child_line], mode="ab")
    runs = by_id(collect_snapshot(config))
    assert runs[parent_id]["model"] == "claude-sonnet-demo"
    assert runs[parent_id]["models"] == ["claude-haiku-demo", "claude-sonnet-demo"]
    assert runs[child_id]["model"] is None
    assert runs[child_id]["models"] == []


def test_claude_incremental_partial_and_truncation(config, monkeypatch):
    human, call, answer, _ = records("claude.jsonl")
    parent, _, pid, _ = claude_paths(config, human)
    today = local_time()
    yesterday = today - timedelta(days=1)
    stamp([human, call], yesterday)
    stamp([answer], today)
    call["message"]["usage"] = {"input_tokens": 5, "output_tokens": 1}
    answer["message"]["usage"] = {"input_tokens": 10, "output_tokens": 2}
    answer["message"]["id"] = "00000000-0000-4000-8000-000000000007"
    encoded = json.dumps(answer).encode()
    jsonl(parent, [human, call], trailing=encoded[:80])
    assert by_id(collect_snapshot(config))[pid]["tokens"]["total"] == 6
    offsets = config.data / "state" / "offsets.json"
    point = json.loads(offsets.read_bytes())[str(parent)]
    assert point["offset"] == parent.stat().st_size - 80
    jsonl(parent, [], trailing=encoded[80:] + b"\n")
    current = collect_snapshot(config)
    assert by_id(current)[pid]["tokens"]["total"] == 18
    with monkeypatch.context() as patch:
        patch.setattr(claude, "binary_open", lambda _: pytest.fail("unchanged transcript was opened"))
        assert collect_snapshot(config)["totals"] == current["totals"]
    jsonl(parent, [answer], mode="wb")
    current = collect_snapshot(config)
    assert by_id(current)[pid]["tokens"]["total"] == 12
    assert current["totals"]["last_7d"]["by_tool"]["claude"]["total"] == 12
    with sqlite3.connect(config.data / "usage.sqlite") as db:
        assert db.execute("SELECT day,total FROM usage_daily").fetchall() == [(today.date().isoformat(), 12)]
        assert db.execute("PRAGMA user_version").fetchone() == (1,)


@pytest.mark.parametrize("live_status,permissions,age,expected", [
    ("idle", False, 3, ("done", "idle")),
    ("idle", False, 1, ("waiting", "idle")),
    ("busy", False, 3, ("running", "busy")),
    ("busy", True, 1, ("waiting", "permissions")),
    ("busy", True, 3, ("done", "idle")),
])
def test_claude_live_and_permission(config, monkeypatch, live_status, permissions, age, expected):
    human, call, _, _ = records("claude.jsonl")
    parent, _, run_id, _ = claude_paths(config, human)
    now = local_time()
    last_activity = now - timedelta(hours=age)
    stamp([human, call], last_activity - timedelta(minutes=1) if permissions else last_activity)
    rows = [human, call]
    if permissions:
        rows.append({"type": "attachment", "timestamp": last_activity.isoformat(),
                     "attachment": {"type": "command_permissions"}})
    rows.append({"type": "custom-title", "timestamp": now.isoformat(), "title": "Renamed"})
    jsonl(parent, rows)
    live, = records("claude-session.json")
    live["status"] = live_status
    live["updatedAt"] = live["statusUpdatedAt"] = int(now.timestamp() * 1000)
    sidecar = config.claude_home / "sessions" / "42.json"
    monkeypatch.setattr(claude, "pid_alive", lambda pid: pid == 42)
    write_json(sidecar, live)

    data = collect_snapshot(config)
    assert data["schema"] == 1
    run = by_id(data)[run_id]
    assert (run["status"], run["status_detail"]) == expected
    activity_iso = iso_local(last_activity.isoformat())
    assert run["updated_at"] == activity_iso
    assert run["idle_since"] == (None if expected[0] == "running" else activity_iso)


def test_claude_refreshes_legacy_activity_checkpoint(config):
    human, _, _, _ = records("claude.jsonl")
    parent, _, run_id, _ = claude_paths(config, human)
    now = local_time()
    stamp([human], now - timedelta(hours=3))
    jsonl(parent, [human, {"type": "system", "timestamp": now.isoformat()}])
    collect_snapshot(config)

    state_path = config.data / "state" / "runs-A.json"
    state = json.loads(state_path.read_bytes())
    state["offsets"][str(parent)].pop("parser_version")
    state["runs"][str(parent)]["updated"] = iso_local(now.isoformat())
    write_json(state_path, state)

    run = by_id(collect_snapshot(config))[run_id]
    assert run["updated_at"] == iso_local(human["timestamp"])


def launch_call(when, command, tool_id, name="Bash"):
    return {
        "type": "assistant", "timestamp": when.isoformat(),
        "message": {"content": [{"type": "tool_use", "id": tool_id, "name": name,
                                 "input": {"command": command}}]},
    }


def test_codex_companion_parent(config, monkeypatch):
    now = local_time()
    human, _, answer, _ = records("claude.jsonl")
    parent, child, parent_id, child_id = claude_paths(config, human)
    stamp([human], now - timedelta(minutes=2))
    stamp([answer], now)
    launched = now - timedelta(seconds=30)
    jsonl(parent, [human, launch_call(launched + timedelta(seconds=10),
                                    "node codex-companion task", "root"), answer])

    child_line, = records("claude-subagent.jsonl")
    other_child = child.with_name("agent-other.jsonl")
    other_id = f"{parent_id}/{other_child.stem}"
    for path, started, offset in ((child, -10, 0), (other_child, -5, 2138)):
        stamp([child_line], launched + timedelta(seconds=started))
        call = launch_call(launched + timedelta(milliseconds=offset),
                           "node /plugin/codex-companion.mjs task", path.stem)
        jsonl(path, [child_line, call, answer])
        write_json(path.with_suffix(".meta.json"), {"agentType": "codex:codex-rescue"})
    # A duplicate tool-use record must not claim a later launch.
    duplicate = launch_call(launched + timedelta(milliseconds=3000),
                            "node /plugin/codex-companion.mjs task", child.stem)
    jsonl(child, [duplicate])

    expected = {"first": (1499, child_id), "second": (3449, other_id),
                "root": (11000, parent_id), "before": (-1000, parent_id)}
    jobs = (config.claude_home / "plugins" / "data" / "codex-openai-codex" /
            "state" / "scope" / "jobs")
    for thread, (offset, _) in expected.items():
        meta, *_ = records("codex.jsonl")
        meta["payload"]["id"] = thread
        stamp([meta], now)
        rollout = config.codex_home / "sessions" / "2026" / "01" / "02" / f"rollout-{thread}.jsonl"
        jsonl(rollout, [meta])
        write_json(jobs / f"task-{thread}.json",
                   {"sessionId": human["sessionId"], "threadId": thread,
                    "createdAt": (launched + timedelta(milliseconds=offset)).isoformat()})
    (jobs / "task-bad.json").write_text("{", encoding="utf-8")

    for attempt in range(2):
        runs = by_id(collect_snapshot(config))
        for thread, (_, owner) in expected.items():
            run_id = f"codex:A:{thread}"
            run = runs[run_id]
            assert (run["parent_id"], run["kind"]) == (owner, "subagent")
            assert run["started_at"] == iso_local(now.isoformat())
            assert run_id in runs[owner]["children"]
            assert (run_id in runs[parent_id]["children"]) == (owner == parent_id)
        assert runs[child_id]["entrypoint"] == "codex:codex-rescue"
        if not attempt:
            monkeypatch.setattr(codex, "_companion_job", lambda _: pytest.fail("unchanged job was opened"))


@pytest.mark.parametrize("command,tool,delay,linked", [
    ("codex exec 'check the build'", "codex", 3, True),
    ("codex e 'check the build'", "codex", 40, False),
    ("opencode run 'check the build'", "opencode", 3, True),
])
def test_direct_tool_launch(config, command, tool, delay, linked):
    started = local_time() - timedelta(seconds=5)
    human, *_ = records("claude.jsonl")
    parent, _, parent_id, _ = claude_paths(config, human)
    jsonl(parent, [launch_call(started - timedelta(seconds=delay), command, "direct", "PowerShell")])
    if tool == "codex":
        meta, *_ = records("codex.jsonl")
        meta["payload"]["id"] = "direct"
        stamp([meta], started)
        jsonl(config.codex_home / "sessions" / "2026" / "01" / "02" / "rollout-direct.jsonl", [meta])
    else:
        with sqlite3.connect(config.opencode_db) as db:
            db.execute("CREATE TABLE session(id TEXT PRIMARY KEY, time_created INTEGER, time_updated INTEGER)")
            db.execute("CREATE TABLE message(id TEXT PRIMARY KEY, session_id TEXT, time_created INTEGER, data TEXT)")
            moment = int(started.timestamp() * 1000)
            db.execute("INSERT INTO session VALUES (?, ?, ?)", ("direct", moment, moment))
    runs = by_id(collect_snapshot(config))
    run_id = f"{tool}:A:direct"
    assert (runs[run_id]["parent_id"], runs[run_id]["kind"]) == (
        (parent_id, "subagent") if linked else (None, "session"))
    assert (run_id in runs[parent_id]["children"]) == linked


def test_codex_cumulative_turns_and_excerpts(config, monkeypatch):
    meta, context, started, human, count, complete, aborted, call = records("codex.jsonl")
    thread = meta["payload"]["id"]
    rid = f"codex:A:{thread}"
    rollout = config.codex_home / "sessions" / "2026" / "01" / "02" / f"rollout-2000-{thread}.jsonl"
    now = local_time()
    prior = now - timedelta(days=1)
    stamp([meta, context, started, human, count, call], prior)
    human["payload"]["message"] = "  " + "x" * 550
    first = {"input_tokens": 125, "cached_input_tokens": 25, "output_tokens": 50,
             "reasoning_output_tokens": 10, "cache_write_input_tokens": 5}
    count["payload"]["info"]["total_token_usage"] = first
    next_count = deepcopy(count)
    stamp([next_count, complete, aborted], now)
    next_count["payload"]["info"]["total_token_usage"] = {
        "input_tokens": 180, "cached_input_tokens": 40, "output_tokens": 80,
        "reasoning_output_tokens": 25, "cache_write_input_tokens": 7}
    jsonl(rollout, [meta, context, started, human, count, call])
    jsonl(config.codex_home / "session_index.jsonl", records("codex-index.jsonl"))
    jsonl(rollout, [next_count, dict(next_count, payload={"type": "token_count", "info": None})])
    current = collect_snapshot(config)
    run = by_id(current)[rid]
    assert run["status"] == "running"
    assert run["title"] == "Synthetic thread"
    assert run["task_excerpt"] == "x" * 500
    assert run["tool_calls"] == 1
    assert run["tokens"] == tokens(140, 80, 40, 7, 25)
    assert current["limits"]["codex"]["primary"]["used_pct"] == 12
    with sqlite3.connect(config.data / "usage.sqlite") as db:
        assert db.execute(
            "SELECT day,input,output,cache_read,cache_write,reasoning,total FROM usage_daily ORDER BY day"
        ).fetchall() == [(prior.date().isoformat(), 100, 50, 25, 5, 10, 180),
                         (now.date().isoformat(), 40, 30, 15, 2, 15, 87)]
    with monkeypatch.context() as patch:
        patch.setattr(codex, "binary_open", lambda _: pytest.fail("unchanged rollout was opened"))
        assert collect_snapshot(config)["totals"] == current["totals"]
    jsonl(rollout, [aborted])
    run = by_id(collect_snapshot(config))[rid]
    assert (run["status"], run["status_detail"]) == ("done", "interrupted")
    complete["payload"]["last_agent_message"] = "\n " + "z" * 1500
    jsonl(rollout, [started, complete])
    run = by_id(collect_snapshot(config))[rid]
    assert run["status_detail"] == "end_turn"
    assert run["report_excerpt"] == "z" * 1000


def test_codex_strips_companion_prefix_from_index_and_first_message_titles(config):
    meta, _, _, human, *_ = records("codex.jsonl")
    thread = meta["payload"]["id"]
    rid = f"codex:A:{thread}"
    rollout = config.codex_home / "sessions" / "2026" / "01" / "02" / f"rollout-2000-{thread}.jsonl"
    index = config.codex_home / "session_index.jsonl"
    message = "  \tCodex Companion Task:  " + "m" * 90 + " \n"
    human["payload"]["message"] = message
    followup = deepcopy(human)
    followup["payload"]["message"] = "Follow-up message"
    stamp([meta, human, followup], local_time())
    jsonl(rollout, [meta, human, followup])

    run = by_id(collect_snapshot(config))[rid]
    assert run["title"] == "m" * 80
    assert run["task_excerpt"] == "Codex Companion Task: " + "m" * 90

    jsonl(index, [{"id": thread, "thread_name": " \n Codex Companion Task: \t" + "i" * 125 + "  "}])
    assert by_id(collect_snapshot(config))[rid]["title"] == "i" * 120

    # An unchanged index from a previous collector version still gets reparsed.
    state_path = config.data / "state" / "runs-A.json"
    state = json.loads(state_path.read_bytes())
    state["offsets"][str(index)].pop("parser_version")
    state["runs"][str(index)]["names"][thread] = ("Codex Companion Task: " + "i" * 125)[:120]
    write_json(state_path, state)
    assert by_id(collect_snapshot(config))[rid]["title"] == "i" * 120

    jsonl(index, [{"id": thread, "thread_name": " Codex Companion Task:  "}])
    assert by_id(collect_snapshot(config))[rid]["title"] == "m" * 80


def test_snapshot_atomic_replacement(config, monkeypatch):
    target = config.data / "agents-A.json"
    snapshot.write(config.data, "A", {"schema": 1, "old": True})
    expected = {"schema": 1, "new": True}
    replace = os.replace

    def observe(source, destination):
        assert source.parent == target.parent and source.match("agents-A.json.*.tmp")
        assert destination == target
        assert json.loads(target.read_bytes()) == {"schema": 1, "old": True}
        assert json.loads(source.read_bytes()) == expected
        replace(source, destination)

    monkeypatch.setattr(os, "replace", observe)
    snapshot.write(config.data, "A", expected)
    assert json.loads(target.read_bytes()) == expected
    assert not list(target.parent.glob("agents-A.json.*.tmp"))


def test_projects_prices_and_limits(config):
    projects = Projects(config.hub_projects_json)
    assert projects.match(r"E:\DEMO\Core\collector") == "HQ"
    assert projects.match(r"E:\demo\core-old") == "Demo"
    assert projects.match(r"C:\Claude-Data\demo\scratch-workspaces\demo") == "scratch"
    path = config.data / "prices.json"
    write_json(path, {"models": [{"match": "claude-*", "input": 2, "output": 5,
                                  "cache_read": 1, "cache_write_5m": 3, "cache_write_1h": 4},
                                 {"match": "claude-sonnet-*", "input": 100}]})
    prices = Prices(path)
    assert prices.cost("claude-sonnet-demo", tokens(10, 8, 7, 8, 3), 6, 2) == 93 / 1_000_000
    assert prices.cost("other", tokens()) is None
    now = local_time()
    write_json(config.data / "limits.json", {
        "captured_at": iso_local((now - timedelta(minutes=2)).timestamp()),
        "five_hour": {"used_percentage": 10, "resets_at": int(now.timestamp())},
        "seven_day": {"used_percentage": 15},
    })
    write_json(config.claude_desktop_data / "demo" / "plan-usage-history.json", {
        "samples": [{"t": int(now.timestamp() * 1000), "u": {"fh": 25}}]
    })
    result = collect_snapshot(config)["limits"]["claude"]
    assert result["source"] == "desktop"
    assert result["five_hour"] == {"used_pct": 25, "resets_at": None, "captured_at": result["as_of"],
                                   "source": "desktop"}
    assert result["seven_day"]["used_pct"] == 15


def test_doctor_reports_last_heartbeat(config, capsys, monkeypatch):
    def offline(*args, **kwargs):
        raise FileNotFoundError

    monkeypatch.setattr(pull.subprocess, "run", offline)
    write_json(config.data / "config.json", {
        "claude_home": str(config.claude_home), "codex_home": str(config.codex_home),
        "claude_desktop_data": str(config.claude_desktop_data),
    })
    assert main(["run", "--once", "--machine", "A", "--data", str(config.data)]) == 0
    assert main(["doctor", "--data", str(config.data)]) == 0
    out = capsys.readouterr().out
    assert "Last heartbeat: {" in out
    assert '"pass_ms":' in out
    assert '"errors": []' in out


def test_ignored_and_malformed_claude_records(config):
    human, call, _, _ = records("claude.jsonl")
    parent, _, run_id, _ = claude_paths(config, human)
    stamp([human, call], local_time())
    jsonl(parent, [{"payload": {"type": "assistant"}, "type": "ignored"}, human, call])
    jsonl(parent, [], trailing=b'{"type":"assistant","broken":}\n')
    heartbeat, _ = collect(config)
    assert heartbeat["parse_errors"]["claude"] == 1
    current = json.loads((config.data / "agents-A.json").read_bytes())
    assert by_id(current)[run_id]["tool_calls"] == 1


def test_source_failure_is_logged_without_message(config, monkeypatch):
    def broken(_ctx):
        raise ValueError("Synthetic private payload")

    monkeypatch.setattr(claude, "collect", broken)
    heartbeat, _ = collect(config)
    assert heartbeat["sources"]["claude"] == "error: ValueError"
    assert heartbeat["sources"]["codex"] == "absent"
    assert heartbeat["errors"] == ["claude: ValueError"]
    log = (config.data / "logs" / "collector-A.log").read_text(encoding="utf-8")
    assert "Traceback (most recent call last):" in log
    assert "Synthetic private payload" not in log
