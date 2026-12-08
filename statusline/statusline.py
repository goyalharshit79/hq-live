import argparse
import json
import math
import os
import sys
import tempfile
from contextlib import contextmanager
from datetime import datetime
from pathlib import Path

WINDOWS = (("five_hour", "5h"), ("seven_day", "wk"))


def default_limits_path() -> Path:
    local = os.environ.get("LOCALAPPDATA")
    base = Path(local) if local else (Path.home() / "AppData" / "Local")
    return base / "HQLivePublic" / "data" / "limits.json"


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
def _writer(path: Path):
    # Competing statuslines can skip publication instead of waiting on a lock.
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.with_name(path.name + ".lock.tmp").open("a+b") as lock:
        if os.name == "nt":
            import msvcrt
            lock.seek(0)
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        try:
            yield
        finally:
            if os.name == "nt":
                try:
                    lock.seek(0)
                    msvcrt.locking(lock.fileno(), msvcrt.LK_UNLCK, 1)
                except OSError:
                    pass
            else:
                fcntl.flock(lock, fcntl.LOCK_UN)


def _read(path: Path):
    try:
        return _object(json.loads(path.read_text(encoding="utf-8-sig")))
    except (FileNotFoundError, ValueError):
        return {}


def _write(path: Path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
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


def _windows(path: Path, updates):
    saved = _read(path)
    stamp = datetime.now().astimezone().isoformat(timespec="milliseconds")
    windows = {}
    for name, _ in WINDOWS:
        previous = _object(saved.get(name))
        if previous:
            windows[name] = dict(previous, captured_at=previous.get("captured_at", saved.get("captured_at")))
        if name in updates:
            windows[name] = dict(updates[name], captured_at=stamp)
    if updates:
        _write(path, dict(windows, source="statusline", captured_at=stamp))
    return windows


def _resolve_target(path=None, argv=None) -> Path:
    if path is not None:
        return Path(path)
    parser = argparse.ArgumentParser(add_help=False)
    parser.add_argument("--data", type=Path)
    parser.add_argument("--output", type=Path)
    args, _ = parser.parse_known_args(argv)
    if args.output is not None:
        return args.output
    if args.data is not None:
        return args.data / "limits.json"
    return default_limits_path()


def main(path=None, argv=None):
    model = ""
    line = ""
    try:
        target = _resolve_target(path, argv)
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
            with _writer(target):
                windows = _windows(target, updates)
        else:
            windows = _windows(target, updates)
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
