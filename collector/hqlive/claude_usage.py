"""Polls the Claude account usage endpoint and writes claude-usage.json.

Reads the Claude Code access token only to call Anthropic's usage endpoint;
the token is never logged or stored. Only percentages and reset times are kept.
"""
import json
import os
import urllib.request
from pathlib import Path
from time import time

from .logsetup import log_exception
from .util import iso_local, staging_path

POLL_SECONDS = 60
URL = "https://api.anthropic.com/api/oauth/usage"
OUTPUT = "claude-usage.json"


def _token(config):
    home = Path(os.environ.get("CLAUDE_CONFIG_DIR") or config.claude_home)
    oauth = json.loads((home / ".credentials.json").read_text(encoding="utf-8-sig")).get("claudeAiOauth") or {}
    if oauth.get("expiresAt", 0) <= time() * 1000 + 30_000:
        raise PermissionError("token expired; Claude Code refreshes it on next use")
    return oauth["accessToken"]


def fetch(config):
    request = urllib.request.Request(URL, headers={
        "Authorization": "Bearer " + _token(config), "anthropic-beta": "oauth-2025-04-20",
        "User-Agent": "claude-code/2.0"})
    with urllib.request.urlopen(request, timeout=15) as response:
        data = json.load(response)
    stamp = iso_local()
    result = {}
    for name in ("five_hour", "seven_day"):
        window = data.get(name) or {}
        used = window.get("utilization")
        if type(used) in (int, float) and 0 <= used <= 100:
            result[name] = {"used_percentage": used, "resets_at": window.get("resets_at"), "captured_at": stamp}
    if not result:
        raise ValueError("no usage windows")
    return result


def refresh(config):
    result = fetch(config)
    target = config.data / OUTPUT
    with staging_path(target) as temporary:
        temporary.write_text(json.dumps(result), encoding="utf-8")
        os.replace(temporary, target)


def poll(config, stop, logger):
    last_error = None
    while not stop.is_set():
        try:
            refresh(config)
            last_error = None
        except Exception as exc:
            if type(exc).__name__ != last_error:  # log each distinct failure once
                last_error = type(exc).__name__
                log_exception(logger, "claude usage", exc)
        if stop.wait(POLL_SECONDS):
            return
