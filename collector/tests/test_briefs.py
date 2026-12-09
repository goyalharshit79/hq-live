import json
import sqlite3
from datetime import timedelta

from hqlive.util import local_time

from test_collector import by_id, collect_snapshot, config, jsonl, records, stamp, write_json  # noqa: F401

PARENT, CHILD, QUIET, REMOTE = (f"00000000-0000-4000-8000-0000000000{n}" for n in (11, 12, 13, 14))


def user(session, text, when):
    return {"type": "user", "timestamp": when.isoformat(), "sessionId": session, "cwd": "C:\\Workspace\\sample-app",
            "origin": {"kind": "human"}, "message": {"role": "user", "content": text}}


def assistant(session, blocks, when, message_id):
    return {"type": "assistant", "timestamp": when.isoformat(), "sessionId": session, "cwd": "C:\\Workspace\\sample-app",
            "message": {"id": message_id, "model": "claude-sonnet-demo", "stop_reason": "end_turn",
                        "content": blocks}}


def tool_result(session, tool_id, text, when):
    return {"type": "user", "timestamp": when.isoformat(), "sessionId": session,
            "message": {"role": "user", "content": [
                {"type": "tool_result", "tool_use_id": tool_id, "content": [{"type": "text", "text": text}]}]}}


def desktop(config, local, cli, **fields):
    path = config.claude_desktop_data / "acct" / "claude-code-sessions" / "org" / "ws" / f"{local}.json"
    write_json(path, dict({"sessionId": local, "cliSessionId": cli, "enabledMcpTools": ["x"] * 50}, **fields))


def transcript(config, folder, session, rows):
    jsonl(config.claude_home / "projects" / folder / f"{session}.jsonl", rows)


def start_call(tool_id, prompt, when):
    return assistant(PARENT, [{"type": "tool_use", "id": tool_id, "name": "mcp__ccd_session__start_session",
                               "input": {"title": "X", "prompt": prompt}}], when, "m-" + tool_id)


def test_start_session_links_child_with_brief_and_report(config):
    now = local_time()
    started = f'Started session "X" (session_id: local_{CHILD}, name: x). It runs on its own.'
    brief = "Clip the stream.\n\nSecond paragraph of the brief. " + "b" * 2500
    transcript(config, "encoded-cwd", PARENT, [
        user(PARENT, "start work", now - timedelta(minutes=9)),
        start_call("t-other", "unrelated brief", now - timedelta(minutes=8)),
        tool_result(PARENT, "t-other", 'Started session "Y" (session_id: local_ffffffff, name: y).',
                    now - timedelta(minutes=8)),
        start_call("t-1", brief, now - timedelta(minutes=7)),
        tool_result(PARENT, "t-1", started, now - timedelta(minutes=7)),
        start_call("t-2", "quiet brief", now - timedelta(minutes=6)),
        tool_result(PARENT, "t-2", f'Started session "Q" (session_id: local_{QUIET}, name: q).',
                    now - timedelta(minutes=6)),
        start_call("t-3", "remote brief", now - timedelta(minutes=5)),
        tool_result(PARENT, "t-3", f'Started session "R" (session_id: local_{REMOTE}, name: r).',
                    now - timedelta(minutes=5)),
    ])
    transcript(config, "encoded-cwd", CHILD, [
        user(CHILD, "child first message", now - timedelta(minutes=6)),
        assistant(CHILD, [{"type": "text", "text": "transcript report"}], now - timedelta(minutes=4), "c1"),
    ])
    # A session whose transcript lives under an alternate project directory still maps.
    transcript(config, "alt-abc", QUIET, [user(QUIET, "quiet first message", now - timedelta(minutes=5))])
    desktop(config, "local_parent", PARENT, title="Parent")
    desktop(config, f"local_{CHILD}", CHILD, spawnedFrom={"sessionId": "local_parent"},
            lastTurnReport="desktop report", title="Child")
    desktop(config, f"local_{QUIET}", QUIET, spawnedFrom={"sessionId": "local_parent"},
            lastTurnReport="quiet desktop report")
    # Missing child transcript: no run here, so no link and no error.
    desktop(config, f"local_{REMOTE}", REMOTE, spawnedFrom={"sessionId": "local_parent"})
    # Unknown parent: skipped gracefully.
    desktop(config, "local_orphan", "00000000-0000-4000-8000-000000000099",
            spawnedFrom={"sessionId": "local_missing"})

    for _ in range(2):  # the second pass is served from the metadata cache
        runs = by_id(collect_snapshot(config))
        child = runs[f"claude:local:{CHILD}"]
        quiet = runs[f"claude:local:{QUIET}"]
        parent = runs[f"claude:local:{PARENT}"]
        assert child["parent_id"] == parent["id"] and quiet["parent_id"] == parent["id"]
        assert set(parent["children"]) == {child["id"], quiet["id"]}
        assert child["task_excerpt"] == " ".join(brief.split())[:2000]
        assert child["report_excerpt"] == "transcript report"
        assert quiet["task_excerpt"] == "quiet brief"
        assert quiet["report_excerpt"] == "quiet desktop report"
        assert parent["parent_id"] is None


def test_send_message_follow_ups_are_appended_to_targets(config):
    now = local_time()
    agent = "a1233d61c884ecda6"
    rows = [user(PARENT, "start", now - timedelta(minutes=30)),
            assistant(PARENT, [{"type": "tool_use", "id": "agent-call", "name": "Agent",
                                "input": {"prompt": "original subagent brief"}}], now - timedelta(minutes=29), "a0")]
    for index in range(7):
        rows.append(assistant(PARENT, [{"type": "tool_use", "id": f"s{index}", "name": "SendMessage",
                                        "input": {"to": agent, "summary": f"note {index}",
                                                  "message": "ignored when a summary exists"}}],
                              now - timedelta(minutes=20 - index), f"a{index + 1}"))
    rows.append(assistant(PARENT, [{"type": "tool_use", "id": "sl", "name": "SendMessage",
                                    "input": {"to": f"local_{CHILD}", "message": "m" * 400}}],
                          now - timedelta(minutes=5), "al"))
    transcript(config, "encoded-cwd", PARENT, rows)
    transcript(config, "encoded-cwd", CHILD, [user(CHILD, "child brief", now - timedelta(minutes=9))])
    desktop(config, f"local_{CHILD}", CHILD)
    sub = config.claude_home / "projects" / "encoded-cwd" / PARENT / "subagents" / f"agent-{agent}.jsonl"
    jsonl(sub, [user(PARENT, "sub first message", now - timedelta(minutes=28))])
    write_json(sub.with_suffix(".meta.json"), {"toolUseId": "agent-call", "agentType": "general"})

    runs = by_id(collect_snapshot(config))
    task = runs[f"claude:local:{PARENT}/agent-{agent}"]["task_excerpt"]
    assert task.startswith("original subagent brief\n\n\u21aa follow-up (")
    assert task.count("follow-up (") == 5
    assert "note 6" in task and "note 2" in task and "note 1" not in task
    assert "ignored" not in task and len(task) <= 2000
    local = runs[f"claude:local:{CHILD}"]["task_excerpt"]
    assert local.startswith("child brief\n\n\u21aa follow-up (") and local.endswith("m" * 300)


def test_follow_ups_respect_the_task_cap():
    from hqlive.sources.claude import _with_follow_ups

    now = local_time().isoformat()
    result = _with_follow_ups("t" * 2000, [[now, "x" * 300]] * 5)
    assert len(result) <= 2000 and "follow-up" in result and result.startswith("t" * 200)


def build_opencode(path, now):
    db = sqlite3.connect(path)
    db.executescript("""
        CREATE TABLE session(id TEXT PRIMARY KEY, parent_id TEXT, directory TEXT, title TEXT, model TEXT,
                             time_created INTEGER, time_updated INTEGER);
        CREATE TABLE message(id TEXT PRIMARY KEY, session_id TEXT, time_created INTEGER,
                             time_updated INTEGER, data TEXT);
        CREATE TABLE part(id TEXT PRIMARY KEY, message_id TEXT, session_id TEXT, time_created INTEGER,
                          time_updated INTEGER, data TEXT);
    """)
    for key, parent, title in (("top", None, "top"), ("kid", "top", "task-1 | kid")):
        db.execute("INSERT INTO session VALUES (?, ?, 'C:\\Workspace\\sample-app', ?, NULL, ?, ?)",
                   (key, parent, title, now, now))
    counter = iter(range(1000))

    def message(session, role, created, parts):
        msg_id = f"msg{next(counter)}"
        data = {"role": role, "time": {"created": created, "completed": created}}
        db.execute("INSERT INTO message VALUES (?, ?, ?, ?, ?)", (msg_id, session, created, created, json.dumps(data)))
        for offset, part in enumerate(parts):
            db.execute("INSERT INTO part VALUES (?, ?, ?, ?, ?, ?)",
                       (f"prt{next(counter)}", msg_id, session, created + offset, created, json.dumps(part)))

    message("top", "user", now - 5000, [{"type": "text", "text": "Please  audit\nthe repo"}])
    message("top", "assistant", now - 4000, [{"type": "step-start"}, {"type": "text", "text": "first thoughts"}])
    message("top", "assistant", now - 3000, [{"type": "tool", "tool": "glob"},
                                             {"type": "text", "text": "final  answer"}])
    # A brief passed as an @file reference arrives as synthetic parts.
    message("kid", "user", now - 2000, [
        {"type": "text", "synthetic": True, "text": 'Called the Read tool with the following input: {"filePath":"b.md"}'},
        {"type": "text", "synthetic": True,
         "text": "<path>C:\\b.md</path>\n<type>file</type>\n<content>\n1: Goal: inventory files\n2: second line\n\n"
                 "(End of file - total 2 lines)\n</content>"},
        {"type": "file", "filename": "b.md"}])
    message("kid", "assistant", now - 1000, [{"type": "text", "text": "kid done"}])
    db.commit()
    db.close()


def test_opencode_task_and_report(config):
    now = int(local_time().timestamp() * 1000)
    build_opencode(config.opencode_db, now)
    with sqlite3.connect(config.opencode_db) as db:
        db.execute("INSERT INTO part VALUES ('bad', 'msg0', 'top', ?, ?, '{')", (now, now))
        db.execute("INSERT INTO part VALUES ('null', 'msg0', 'top', ?, ?, 'null')", (now, now))
    db.close()
    for _ in range(2):
        runs = by_id(collect_snapshot(config))
        top, kid = runs["opencode:local:top"], runs["opencode:local:kid"]
        assert (top["task_excerpt"], top["report_excerpt"]) == ("Please audit the repo", "final answer")
        # Native parent is preserved even when title has a "name | title" prefix.
        assert kid["parent_id"] == top["id"]
        assert kid["kind"] == "subagent"
        assert kid["task_excerpt"] == "Goal: inventory files second line"
        assert kid["report_excerpt"] == "kid done"
    # A later reply replaces the report; the task is kept from the first prompt.
    db = sqlite3.connect(config.opencode_db)
    db.execute("INSERT INTO message VALUES ('late', 'top', ?, ?, ?)",
               (now, now + 10, json.dumps({"role": "assistant", "time": {"created": now, "completed": now}})))
    db.execute("INSERT INTO part VALUES ('latep', 'late', 'top', ?, ?, ?)",
               (now, now + 10, json.dumps({"type": "text", "text": "later answer"})))
    db.execute("UPDATE session SET time_updated = ? WHERE id = 'top'", (now + 10,))
    db.commit()
    db.close()
    top = by_id(collect_snapshot(config))["opencode:local:top"]
    assert (top["task_excerpt"], top["report_excerpt"]) == ("Please audit the repo", "later answer")


def codex_rollout(config, thread, rows):
    path = config.codex_home / "sessions" / "2026" / "01" / "02" / f"rollout-{thread}.jsonl"
    jsonl(path, rows)


def test_codex_task_from_item_completed_and_companion_job(config):
    now = local_time()
    meta, *_ = records("codex.jsonl")
    done = {"timestamp": now.isoformat(), "type": "event_msg", "payload": {
        "type": "item_completed", "item": {"type": "UserMessage", "content": [
            {"type": "text", "text": "<task>\nrollout prompt " + "p" * 2500 + "\n</task>"}]}}}
    direct = "00000000-0000-4000-8000-0000000000a1"
    launched = "00000000-0000-4000-8000-0000000000a2"
    for thread in (direct, launched):
        stamp([meta], now)
        codex_rollout(config, thread, [dict(meta, payload=dict(meta["payload"], id=thread))]
                      + ([done] if thread == direct else []))
    jobs = config.claude_home / "plugins" / "data" / "codex-openai-codex" / "state" / "scope" / "jobs"
    write_json(jobs / "task-1.json", {
        "sessionId": PARENT, "threadId": launched, "createdAt": now.isoformat(),
        "request": {"prompt": "<task>\nCut RAM use.\n\nContext: lots.\n</task>", "model": "x"}})

    runs = by_id(collect_snapshot(config))
    assert runs[f"codex:local:{direct}"]["task_excerpt"].startswith("<task> rollout prompt")
    assert len(runs[f"codex:local:{direct}"]["task_excerpt"]) == 2000
    assert runs[f"codex:local:{launched}"]["task_excerpt"] == "Cut RAM use. Context: lots."
