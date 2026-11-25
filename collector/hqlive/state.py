import json

from .util import atomic_json, read_json


def signature(stat):
    return dict(size=stat.st_size, mtime=stat.st_mtime_ns, inode_hint=stat.st_ino)


class State:
    def __init__(self, config):
        directory = config.data / "state"
        self.path = directory / f"runs-{config.machine}.json"
        self.offsets_path = directory / "offsets.json"
        saved = read_json(self.path, {})
        self.runs = saved.get("runs", {})
        # Commit checkpoints with aggregates so a crash between the two
        # replacements cannot cause a transcript delta to be applied twice.
        self.offsets = saved.get("offsets", {})
        self.metadata = saved.get("metadata", {})
        self.dirty = False

    def save(self):
        if self.dirty or not self.offsets_path.exists():
            atomic_json(self.offsets_path, self.offsets)
            atomic_json(self.path, {"runs": self.runs, "offsets": self.offsets,
                                    "metadata": self.metadata})
            self.dirty = False

    def cached(self, path, reader, absent=None):
        key = str(path)
        try:
            current = signature(path.stat())
        except FileNotFoundError:
            if key in self.metadata:
                del self.metadata[key]
                self.dirty = True
            return absent
        previous = self.metadata.get(key)
        if previous and previous["signature"] == current:
            return previous["value"]
        value = reader(path)
        self.metadata[key] = {"signature": current, "value": value}
        self.dirty = True
        return value

    def scan(self, path, stat, tool, parser, opener, *, compressed=False):
        key = str(path)
        current = signature(stat)
        previous = self.offsets.get(key, {})
        offset = previous.get("offset", 0)
        if previous == dict(current, offset=offset):
            return self.runs[key]
        reset = (not previous or compressed or current["size"] < previous["size"]
                 or current["inode_hint"] != previous["inode_hint"]
                 or (current["size"] == previous["size"] and offset == current["size"]))
        aggregate = {"tool": tool, "parse_errors": 0} if reset else self.runs[key]
        offset = 0 if reset else offset
        remaining = -1 if compressed else current["size"] - offset
        with opener(path) as stream:
            if offset:
                stream.seek(offset)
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
        self.runs[key] = aggregate
        self.offsets[key] = dict(current, offset=offset)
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


def binary_open(path):
    return path.open("rb")


def json_record(raw):
    return json.loads(raw)
