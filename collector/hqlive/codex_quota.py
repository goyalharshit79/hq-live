import json
import os
import shutil
import subprocess
from queue import Empty, Queue
from pathlib import Path
from threading import Thread
from time import monotonic

from .util import iso_local

POLL_SECONDS = 60
NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)


def _sample(result):
    buckets = result.get("rateLimitsByLimitId") or {}
    quota = buckets.get("codex") or result.get("rateLimits")
    if not isinstance(quota, dict) or quota.get("limitId") not in (None, "codex"):
        raise ValueError("Codex quota missing")
    stamp = iso_local()
    sample = dict(as_of=stamp, source="account", machine="A")
    for name in ("primary", "secondary"):
        window = quota.get(name)
        if not isinstance(window, dict):
            continue
        used = window.get("usedPercent")
        minutes = window.get("windowDurationMins")
        reset = window.get("resetsAt")
        if type(used) in (int, float) and 0 <= used <= 100:
            sample[name] = dict(
                used_pct=used, captured_at=stamp,
                window_minutes=minutes if type(minutes) is int and minutes > 0 else None,
                resets_at=iso_local(reset) if type(reset) is int and reset > 0 else None,
            )
    return sample


def _executable():
    executable = shutil.which("codex.exe" if os.name == "nt" else "codex")
    if executable:
        return executable
    if os.name == "nt":
        # Scheduled tasks may lack the app's CLI on PATH.
        package = subprocess.run(
            ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
             "(Get-AppxPackage -Name OpenAI.Codex).InstallLocation"],
            capture_output=True, text=True, timeout=5, creationflags=NO_WINDOW,
        )
        for root in package.stdout.splitlines():
            candidate = Path(root.strip()) / "app" / "resources" / "codex.exe"
            if candidate.is_absolute() and candidate.is_file():
                return candidate
    raise FileNotFoundError("Codex CLI")


def read(config):
    environment = dict(os.environ, CODEX_HOME=str(config.codex_home))
    with subprocess.Popen([_executable(), "app-server"], cwd=config.data, env=environment,
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                          text=True, encoding="utf-8", creationflags=NO_WINDOW) as process:
        messages = Queue()

        def receive():
            try:
                for line in process.stdout:
                    message = json.loads(line)
                    if isinstance(message, dict) and "id" in message:
                        messages.put(message)
            except (OSError, UnicodeError, ValueError):
                pass
            finally:
                messages.put(None)

        reader = Thread(target=receive, name="hqlive-codex-rpc", daemon=True)
        reader.start()
        deadline = monotonic() + 12

        def send(message):
            process.stdin.write(json.dumps(message) + "\n")
            process.stdin.flush()
            if "id" not in message:
                return None
            while (reply := messages.get(timeout=max(0, deadline - monotonic()))) is not None:
                if reply["id"] == message["id"]:
                    result = reply.get("result")
                    if isinstance(result, dict):
                        return result
                    break
            raise ValueError("Codex app-server request failed")

        try:
            send(dict(id=1, method="initialize", params={
                "clientInfo": {"name": "hq_live", "version": "1.0"},
            }))
            send(dict(method="initialized"))
            return _sample(send(dict(id=2, method="account/rateLimits/read")))
        finally:
            process.kill()
            reader.join(timeout=2)


def poll(config, stop, publish, logger):
    while not stop.is_set():
        try:
            publish(read(config))
        except (OSError, ValueError, OverflowError, Empty, subprocess.TimeoutExpired) as exc:
            logger.warning("Codex quota refresh failed (%s)", type(exc).__name__)
        stop.wait(POLL_SECONDS)
