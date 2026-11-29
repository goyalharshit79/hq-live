"""Offline summary of the user's global agent rules.

A model writes the summary only when a source file changes (fingerprint
mismatch). The app just reads rules-summary.json, so it never waits on a model.
"""
import hashlib
import json
import os
import shutil
import subprocess
import tempfile
from pathlib import Path
from time import monotonic

from .logsetup import log_exception
from .util import iso_local, staging_path

POLL_SECONDS = 60
RETRY_SECONDS = 1800
TIMEOUT_SECONDS = 240
NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)
OUTPUT = "rules-summary.json"

INSTRUCTIONS = """You turn the global rules that govern AI coding agents on one person's computer into a glanceable dashboard.
The source files are below, each under a '=== path ===' header. Capture only rules actually in effect. Do not invent
rules. Never copy secrets, tokens or credential file paths.

Return ONLY one JSON object, no markdown fence:
{"categories":[{"title":"...","icon":"...","rules":[{"label":"...","value":"...","detail":"..."}]}]}

Style: NO sentences. Each rule is a setting: "label" is a 1-3 word name (e.g. "Default model", "Handoff at",
"Compaction"), "value" is 1-4 words or a number (e.g. "Sonnet 5.5 · medium", "60%", "Codex", "Off", "50% of context").
"detail" is optional, max 12 words, only for a needed caveat or who it applies to (Claude, Codex, both).
Put the tool name in the label or detail, not as a sentence. Merge duplicates across Claude and Codex files.

Categories (drop empty ones, this order) with the icon key to use:
Models (model), Agent handoffs (handoff), Usage limits (limits), Context and compaction (context),
Machines (machines), Status and reporting (status), Permissions and safety (safety), Style (style), Other (other).
At most 7 rules per category."""


def sources(config):
    claude = Path(os.environ.get("CLAUDE_CONFIG_DIR") or config.claude_home)
    codex = Path(os.environ.get("CODEX_HOME") or config.codex_home)
    files = [claude / "CLAUDE.md", claude / "settings.json",
             codex / "AGENTS.override.md", codex / "AGENTS.md", codex / "config.toml"]
    rules = codex / "rules"
    if rules.is_dir():
        files += sorted(rules.glob("*.rules"))
    return [path for path in files if path.is_file()]


def _read(path, limit=60_000):
    try:
        return path.read_text(encoding="utf-8-sig", errors="replace")[:limit]
    except OSError:
        return ""


def fingerprint(config):
    digest = hashlib.sha256(INSTRUCTIONS.encode())
    for path in sources(config):
        digest.update(str(path).encode())
        digest.update(_read(path).encode())
    return digest.hexdigest()


def _prompt(config):
    parts = [INSTRUCTIONS]
    for path in sources(config):
        parts.append(f"\n=== {path} ===\n{_read(path)}")
    return "\n".join(parts)


def _parse(text):
    start, end = text.find("{"), text.rfind("}")
    data = json.loads(text[start:end + 1])
    clean = []
    for category in data["categories"]:
        rules = []
        for rule in category["rules"]:
            label, value = str(rule["label"]).strip(), str(rule["value"]).strip()
            if label and value:
                rules.append({"label": label, "value": value, "detail": str(rule.get("detail") or "").strip()})
        if rules:
            clean.append({"title": str(category["title"]).strip(),
                          "icon": str(category.get("icon") or "other").strip(), "rules": rules})
    if not clean:
        raise ValueError("empty summary")
    return clean


def _generate(config):
    codex = shutil.which("codex")
    if codex is None:
        raise FileNotFoundError("codex")
    model = os.environ.get("HQLIVE_RULES_MODEL", "gpt-6.2-sol")
    with tempfile.TemporaryDirectory(prefix="hqlive-rules-") as scratch:
        answer = Path(scratch) / "answer.txt"
        subprocess.run([codex, "exec", "--skip-git-repo-check", "--ephemeral", "-s", "read-only",
                        "-m", model, "-c", 'model_reasoning_effort="low"',
                        "-C", scratch, "-o", str(answer), "-"],
                       input=_prompt(config), text=True, encoding="utf-8", timeout=TIMEOUT_SECONDS,
                       creationflags=NO_WINDOW, capture_output=True, check=True)
        return _parse(answer.read_text(encoding="utf-8")), model


def refresh(config, force=False):
    """Regenerate when the sources changed. Returns True if a new summary was written."""
    target = config.data / OUTPUT
    current = fingerprint(config)
    try:
        existing = json.loads(target.read_text(encoding="utf-8-sig"))
    except (OSError, ValueError):
        existing = {}
    if not force and existing.get("fingerprint") == current:
        return False
    categories, model = _generate(config)
    payload = dict(generated_at=iso_local(), fingerprint=current, model=model,
                   source_count=len(sources(config)), categories=categories)
    with staging_path(target) as temporary:
        temporary.write_text(json.dumps(payload, indent=1, ensure_ascii=False), encoding="utf-8")
        os.replace(temporary, target)
    return True


def poll(config, stop, logger):
    failed_at = None
    failed_for = None
    while not stop.is_set():
        fp = None
        try:
            fp = fingerprint(config)
            backoff = failed_for == fp and failed_at is not None and monotonic() - failed_at < RETRY_SECONDS
            if not backoff and refresh(config):
                logger.info("rules summary regenerated")
            failed_at = failed_for = None
        except Exception as exc:
            failed_at, failed_for = monotonic(), fp
            log_exception(logger, "rules summary", exc)
        if stop.wait(POLL_SECONDS):
            return
