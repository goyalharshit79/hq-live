import ctypes
import json
import os
import re
import time
from contextlib import contextmanager
from datetime import datetime
from functools import cache
from pathlib import Path
from tempfile import NamedTemporaryFile


def local_time(value=None):
    if value is None:
        return datetime.now().astimezone()
    if isinstance(value, (int, float)):
        if abs(value) >= 100_000_000_000:
            value /= 1000
        return datetime.fromtimestamp(value).astimezone()
    return datetime.fromisoformat(value).astimezone()


def iso_local(value=None):
    return local_time(value).isoformat(timespec="milliseconds")


TASK_CAP = 2000
REPORT_CAP = 2000


def excerpt(value, limit):
    if not isinstance(value, str):
        return ""
    parts = []
    remaining = limit
    for match in re.finditer(r"\S+", value):
        if parts:
            remaining -= 1
        start = match.start()
        parts.append(value[start:min(match.end(), start + remaining)])
        remaining -= len(parts[-1])
        if remaining <= 1:
            break
    return " ".join(parts)


def read_json(path, default):
    try:
        with path.open(encoding="utf-8-sig") as handle:
            return json.load(handle)
    except FileNotFoundError:
        return default


@contextmanager
def staging_path(path: Path):
    path.parent.mkdir(parents=True, exist_ok=True)
    with NamedTemporaryFile(dir=path.parent, prefix=path.name + ".", suffix=".tmp", delete=False) as handle:
        temporary = Path(handle.name)
    try:
        yield temporary
    finally:
        temporary.unlink(missing_ok=True)


def atomic_json(path: Path, value, *, indent=None):
    with staging_path(path) as temporary:
        with temporary.open("w", encoding="utf-8", newline="\n") as handle:
            if indent is None:
                text = json.dumps(value, ensure_ascii=True, separators=(",", ":"))
            else:
                text = json.dumps(value, ensure_ascii=True, indent=indent)
            handle.write(text + "\n")
        os.replace(temporary, path)


@contextmanager
def writer_lock(data: Path):
    path = data / "state" / "collector.lock"
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("a+b") as lock:
        if os.name == "nt":
            import msvcrt
            lock.seek(0)
            while True:
                try:
                    msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
                    break
                except OSError:
                    time.sleep(0.05)
        else:
            import fcntl
            fcntl.flock(lock, fcntl.LOCK_EX)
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


def pid_alive(pid):
    if pid <= 0:
        return False
    if os.name != "nt":
        try:
            os.kill(pid, 0)
            return True
        except PermissionError:
            return True
        except ProcessLookupError:
            return False
    api = _process_api()
    handle = api.OpenProcess(0x00100000, False, pid)  # SYNCHRONIZE
    if not handle:
        return ctypes.get_last_error() == 5  # Access to an existing process denied.
    try:
        return api.WaitForSingleObject(handle, 0) == 258  # WAIT_TIMEOUT
    finally:
        api.CloseHandle(handle)


@cache
def _process_api():
    from ctypes import wintypes

    api = ctypes.WinDLL("kernel32", use_last_error=True)
    api.OpenProcess.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
    api.OpenProcess.restype = wintypes.HANDLE
    api.WaitForSingleObject.argtypes = (wintypes.HANDLE, wintypes.DWORD)
    api.WaitForSingleObject.restype = wintypes.DWORD
    api.CloseHandle.argtypes = (wintypes.HANDLE,)
    return api
