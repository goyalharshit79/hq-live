
import json
import math
import os
import sys
import tempfile
from contextlib import contextmanager
from datetime import datetime
from pathlib import Path

LIMITS = Path(__file__).resolve().parents[1] / "limits.json"
WINDOWS = (("five_hour", "5h"), ("seven_day", "wk"))


def _object(value):
    return value if isinstance(value, dict) else {}


def _percent(value):
    return value if type(value) in (int, float) and 0 <= value <= 100 and math.isfinite(value) else None


def _reset(value):
    if isinstance(value, str):
        stamp = datetime.fromisoformat(value)
    elif type(value) in (int, float):
        stamp = datetime.fromtimestamp(value)
    else:
        raise ValueError("Invalid reset time")
    return stamp.astimezone().isoformat()


@contextmanager
def _writer(path):
    # Competing statuslines can skip publication instead of waiting on a lock.
    with path.with_name(path.name + ".lock.tmp").open("a+b") as lock:
        if os.name == "nt":
            import msvcrt
            lock.seek(0)
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        yield


def _read(path):
    try:
        return _object(json.loads(path.read_text(encoding="utf-8-sig")))
    except (FileNotFoundError, ValueError):
        return {}


def _write(path, data):
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", dir=path.parent,
                                         prefix="limits-", suffix=".tmp", delete=False) as stream:
            temporary = Path(stream.name)
            json.dump(data, stream, separators=(",", ":"))
        os.replace(temporary, path)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def _windows(path, updates):
    saved = _read(path)
    stamp = datetime.now().astimezone().isoformat(timespec="milliseconds")
    windows = {}
    for name, _ in WINDOWS:
        previous = _object(saved.get(name))
        if previous:
            windows[name] = dict(previous, captured_at=previous.get("captured_at", saved.get("captured_at")))
        if name in updates:
            sample = dict(windows.get(name, {}), **updates[name])
            windows[name] = dict(sample, captured_at=stamp)
    if updates:
        _write(path, dict(windows, source="statusline", captured_at=stamp))
    return windows


def main(path=None):
    model = ""
    line = ""
    path = LIMITS if path is None else path
    try:
        payload = _object(json.load(sys.stdin))
        model = _object(payload.get("model")).get("display_name")
        model = " ".join(model.split()) if isinstance(model, str) else ""
        updates = {}
        rate_limits = _object(payload.get("rate_limits"))
        for name, _ in WINDOWS:
            window = _object(rate_limits.get(name))
            used = _percent(window.get("used_percentage"))
            if used is None:
                continue
            sample = {"used_percentage": used}
            try:
                sample["resets_at"] = _reset(window.get("resets_at"))
            except (ValueError, OSError, OverflowError):
                pass
            updates[name] = sample
        if updates:
            with _writer(path):
                windows = _windows(path, updates)
        else:
            windows = _windows(path, updates)
        parts = [model] if model else []
        for name, label in WINDOWS:
            window = windows.get(name, {})
            used = _percent(window.get("used_percentage", window.get("used_pct")))
            if used is not None:
                parts.append(f"{label} {used:.0f}%")
        line = " \u00b7 ".join(parts)
    except Exception:
        line = model
    try:
        print(line)
    except (OSError, ValueError):
        pass


if __name__ == "__main__":
    main()
