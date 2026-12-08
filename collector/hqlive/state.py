import json
from copy import deepcopy
from hashlib import sha1
from pathlib import Path

from .util import atomic_json, read_json


def signature(stat):
    return dict(size=stat.st_size, mtime=stat.st_mtime_ns, inode_hint=stat.st_ino)


def sqlite_marks(path, stat=None):
    def mark(file):
        try:
            return signature(file.stat())
        except FileNotFoundError:
            return None

    return [signature(stat) if stat is not None else mark(path),
            mark(path.with_name(path.name + "-wal"))]


def fingerprint(stream, offset):
    stream.seek(0)
    head = sha1(stream.read(min(offset, 4096))).hexdigest()
    tail_start = max(0, offset - 256)
    stream.seek(tail_start)
    tail = sha1(stream.read(offset - tail_start)).hexdigest()
    return [head, tail]


class State:
    def __init__(self, config):
        directory = config.data / "state"
        self.path = directory / f"runs-{config.machine}.json"
        self.offsets_path = directory / "offsets.json"
        self._disk_signature = None
        self.opencode_output = None
        self.codex_archive_errors = {}
        self.store_cache = None
        self.pass_count = 0
        self.dirty = False
        self._load_disk()

    def _file_signature(self):
        try:
            return signature(self.path.stat())
        except FileNotFoundError:
            return None

    def _load_disk(self):
        saved = read_json(self.path, {})
        self.runs = saved.get("runs", {})
        # Commit checkpoints with aggregates so a crash between the two
        # replacements cannot cause a transcript delta to be applied twice.
        self.offsets = saved.get("offsets", {})
        self.metadata = saved.get("metadata", {})
        self.opencode = saved.get("opencode", {})
        self._disk_signature = self._file_signature()
        self.dirty = False

    def refresh_if_changed(self):
        current = self._file_signature()
        if current != self._disk_signature:
            self._load_disk()
            self.opencode_output = None
            self.store_cache = None

    def save(self):
        if self.dirty or not self.offsets_path.exists():
            atomic_json(self.offsets_path, self.offsets)
            atomic_json(self.path, {"runs": self.runs, "offsets": self.offsets,
                                    "metadata": self.metadata, "opencode": self.opencode})
            self._disk_signature = self._file_signature()
            self.dirty = False

    def cached(self, path, reader, absent=None, *, owner=None, max_age=False, mtime_only=False,
               stat=None, cache_version=None):
        key = str(path)
        try:
            current = signature(stat if stat is not None else path.stat())
        except FileNotFoundError:
            if key in self.metadata:
                del self.metadata[key]
                self.dirty = True
            return absent
        previous = self.metadata.get(key)
        if (previous and previous.get("owner") == owner and previous.get("max_age", False) == max_age
                and previous.get("cache_version") == cache_version):
            old = previous["signature"]
            if old == current or (mtime_only and old["mtime"] == current["mtime"]):
                return previous["value"]
        value = reader(path)
        self.metadata[key] = {"signature": current, "value": value,
                              "owner": owner, "max_age": max_age}
        if cache_version is not None:
            self.metadata[key]["cache_version"] = cache_version
        self.dirty = True
        return value

    def scan(self, path, stat, tool, parser, opener, *, compressed=False, parser_version=None):
        key = str(path)
        current = signature(stat)
        previous = self.offsets.get(key, {})
        offset = previous.get("offset", 0)
        fields = ("size", "mtime") if compressed else current.keys()
        version_changed = previous.get("parser_version") != parser_version
        if not version_changed and all(previous.get(field) == current[field] for field in fields):
            return self.runs[key]
        reset = (not previous or version_changed or compressed or current["size"] < previous["size"]
                 or current["inode_hint"] != previous["inode_hint"]
                 or (current["size"] == previous["size"] and offset == current["size"]))
        with opener(path) as stream:
            if not reset and offset:
                # A legacy checkpoint cannot distinguish a rewrite from an append.
                reset = previous.get("fingerprint") != fingerprint(stream, offset)
            aggregate = {"tool": tool, "parse_errors": 0} if reset else deepcopy(self.runs[key])
            offset = 0 if reset else offset
            if not compressed:
                stream.seek(offset)
            remaining = -1 if compressed else current["size"] - offset
            while remaining:
                raw = stream.readline(remaining)
                if not raw.endswith(b"\n"):
                    break
                offset += len(raw)
                if not compressed:
                    remaining -= len(raw)
                try:
                    parser(aggregate, raw)
                except (ValueError, TypeError, AttributeError, OverflowError, KeyError):
                    aggregate["parse_errors"] += 1
            mark = dict(current, offset=offset)
            if parser_version is not None:
                mark["parser_version"] = parser_version
            if not compressed:
                mark["fingerprint"] = fingerprint(stream, offset)
        self.runs[key] = aggregate
        self.offsets[key] = mark
        self.dirty = True
        return aggregate

    def prune(self, cutoff_ns):
        old = [key for key, mark in self.offsets.items()
               if mark["mtime"] < cutoff_ns and self.runs[key]["tool"] != "codex-index"]
        for key in old:
            del self.offsets[key]
            del self.runs[key]
        if old:
            self.dirty = True
        old_metadata = []
        for key, entry in self.metadata.items():
            owner = entry.get("owner")
            path = Path(key)
            if owner is None and path.suffixes[-2:] == [".meta", ".json"]:
                owner = str(path.with_suffix("").with_suffix(".jsonl"))
            pid_file = path.parent.name == "sessions" and path.stem.isdecimal()
            expired = ((entry.get("max_age") or pid_file)
                       and entry["signature"]["mtime"] < cutoff_ns)
            if expired or (owner is not None and owner not in self.offsets):
                old_metadata.append(key)
                continue
            try:
                if not path.is_file():
                    old_metadata.append(key)
            except OSError:
                # A temporarily inaccessible source has not necessarily vanished.
                continue
        for key in old_metadata:
            del self.metadata[key]
        self.dirty |= bool(old_metadata)


def binary_open(path):
    return path.open("rb")


def json_record(raw):
    return json.loads(raw)
