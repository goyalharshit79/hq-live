"""Seed a redirected Windows profile with recent, synthetic sessions."""

import json
import os
import sqlite3
import sys
from datetime import datetime, timezone
from pathlib import Path


fixtures = Path(__file__).resolve().parents[2] / "collector" / "tests" / "fixtures"
now = datetime.now(timezone.utc)
stamp = now.isoformat(timespec="milliseconds")
millis = int(now.timestamp() * 1000)
claude = Path(os.environ["CLAUDE_CONFIG_DIR"])
codex = Path(os.environ["CODEX_HOME"])
opencode = Path(os.environ["XDG_DATA_HOME"]) / "opencode" / "opencode.db"


def write_transcript(fixture, target):
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(
        (fixtures / fixture).read_text(encoding="utf-8").replace("2026-01-02T03:04:05.000Z", stamp),
        encoding="utf-8",
    )


write_transcript("claude.jsonl", claude / "projects" / "sample" / "00000000-0000-4000-8000-000000000001.jsonl")
write_transcript("codex.jsonl", codex / "sessions" / now.strftime("%Y/%m/%d") / "rollout-sample.jsonl")
opencode.parent.mkdir(parents=True, exist_ok=True)
with sqlite3.connect(opencode) as db:
    db.executescript("""
        CREATE TABLE session(id TEXT PRIMARY KEY, directory TEXT, title TEXT,
                             time_created INTEGER, time_updated INTEGER);
        CREATE TABLE message(id TEXT PRIMARY KEY, session_id TEXT, time_created INTEGER,
                             time_updated INTEGER, data TEXT);
        CREATE TABLE part(id TEXT PRIMARY KEY, message_id TEXT, session_id TEXT,
                          time_created INTEGER, time_updated INTEGER, data TEXT);
    """)
    db.execute("INSERT INTO session VALUES (?, ?, ?, ?, ?)",
               ("sample", r"C:\Workspace\sample-app", "Smoke session", millis, millis))
    for role, body in (("user", "Synthetic prompt"), ("assistant", "Synthetic reply")):
        payload = {"role": role, "time": {"created": millis, "completed": millis},
                   "modelID": "smoke", "tokens": {"input": 5, "output": 3}}
        db.execute("INSERT INTO message VALUES (?, 'sample', ?, ?, ?)", (role, millis, millis, json.dumps(payload)))
        db.execute("INSERT INTO part VALUES (?, ?, 'sample', ?, ?, ?)",
                   (role, role, millis, millis, json.dumps({"type": "text", "text": body})))

# The scheduler launches jobs with the account environment, not this shell's.
if os.environ.get("HQLIVE_TEST_SKIP_SCHEDULED_TASK") != "1":
    initial_data = Path(sys.argv[1])
    initial_data.mkdir(parents=True, exist_ok=True)
    (initial_data / "config.json").write_text(json.dumps({
        "claude_home": str(claude), "codex_home": str(codex), "opencode_db": str(opencode),
        "sources": {"claude_desktop": False},
    }), encoding="utf-8")
