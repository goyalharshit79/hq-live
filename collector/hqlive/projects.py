import ntpath

from .util import read_json


def _registry(path):
    registry = read_json(path, {})
    entries = registry.get("projects", []) if isinstance(registry, dict) else registry
    return [[entry["path"], entry["name"]] for entry in entries
            if entry.get("path") and entry.get("name")]


class Projects:
    def __init__(self, path, *, state=None):
        entries = [] if path is None else (state.cached(path, _registry, []) if state else _registry(path))
        self.paths = sorted(
            ((ntpath.normcase(ntpath.normpath(path)).rstrip("\\"), name)
             for path, name in entries),
            key=lambda pair: len(pair[0]), reverse=True,
        )

    def match(self, cwd):
        if not cwd:
            return ""
        normalized = ntpath.normcase(ntpath.normpath(cwd))
        parts = normalized.split("\\")
        if "claude-data" in parts and "scratch-workspaces" in parts[parts.index("claude-data") + 1:]:
            return "scratch"
        for prefix, name in self.paths:
            if normalized == prefix or normalized.startswith(prefix + "\\"):
                return name
        return ntpath.basename(ntpath.normpath(cwd))
