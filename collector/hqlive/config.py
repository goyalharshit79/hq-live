import json
import os
import re
import sqlite3
from contextlib import closing
from dataclasses import dataclass, field
from fnmatch import fnmatch
from functools import cached_property
from pathlib import Path
from stat import S_ISDIR, S_ISREG

from .util import iso_local, read_json

try:
    from compression import zstd
except ImportError:
    zstd = None

SOURCE_NAMES = ("claude", "claude_desktop", "codex", "opencode")
_PATH_KEYS = {
    "claude": "claude_home",
    "claude_desktop": "claude_desktop_data",
    "codex": "codex_home",
    "opencode": "opencode_db",
}


def _user_profile() -> Path:
    raw = os.environ.get("USERPROFILE")
    return Path(raw) if raw else Path.home()


def _local_appdata() -> Path:
    raw = os.environ.get("LOCALAPPDATA")
    return Path(raw) if raw else (_user_profile() / "AppData" / "Local")


def default_data_dir() -> Path:
    return _local_appdata() / "HQLivePublic" / "data"


def expand_path(raw: str | Path) -> Path:
    text = str(raw)
    if text == "~" or text.startswith(("~/", "~\\")):
        text = str(_user_profile()) + text[1:]
    text = text.replace("%USERPROFILE%", str(_user_profile()))
    text = text.replace("%LOCALAPPDATA%", str(_local_appdata()))
    return Path(os.path.expanduser(os.path.expandvars(text)))


def default_config_dict() -> dict:
    return {
        "collect_interval_s": 15,
        "running_window_s": 90,
        "waiting_max_idle_s": 7200,
        "history_days": 14,
        "sources": {name: True for name in SOURCE_NAMES},
    }


def _default_enabled() -> dict[str, bool]:
    return {name: True for name in SOURCE_NAMES}


@dataclass(frozen=True)
class Config:
    data: Path
    machine: str = "local"
    collect_interval_s: int = 15
    running_window_s: int = 90
    waiting_max_idle_s: int = 7200
    history_days: int = 14
    claude_home: Path | None = None
    codex_home: Path | None = None
    opencode_db: Path | None = None
    claude_desktop_data: Path | None = None
    sources_enabled: dict[str, bool] = field(default_factory=_default_enabled)
    discovered_paths: dict[str, dict] = field(default_factory=dict)

    def source_enabled(self, name: str) -> bool:
        if name not in SOURCE_NAMES:
            return True
        return bool(self.sources_enabled.get(name, True))

    @cached_property
    def _runtime_paths(self):
        return {}

    def resolved_path(self, name: str) -> Path:
        explicit = getattr(self, _PATH_KEYS[name])
        if explicit is not None:
            return explicit
        # Keep file/DB probes out of the polling loop. A new Config or a change
        # to the source environment triggers resolution again.
        key = name, tuple(os.environ.get(var) for var in _ENV_KEYS[name])
        if key not in self._runtime_paths:
            self._runtime_paths[key] = Path(probe_source(self, name)["path"])
        return self._runtime_paths[key]

    @classmethod
    def load(cls, data=None):
        data_path = default_data_dir() if data is None else expand_path(data)
        config_file = data_path / "config.json"
        overrides = read_json(config_file, {})
        if not isinstance(overrides, dict):
            raise ValueError("config.json must be a JSON object")

        int_fields = ("collect_interval_s", "running_window_s", "waiting_max_idle_s", "history_days")
        values = {}
        baseline = cls(data_path)
        for key in int_fields:
            value = overrides.get(key, getattr(baseline, key))
            if type(value) is not int or value <= 0:
                raise ValueError(key)
            values[key] = value

        machine = overrides.get("machine", "local")
        if machine != "local":
            raise ValueError("machine")
        values["machine"] = "local"

        enabled = _default_enabled()
        paths: dict[str, Path | None] = {key: None for key in _PATH_KEYS.values()}

        sources_cfg = overrides.get("sources")
        if sources_cfg is not None:
            if not isinstance(sources_cfg, dict):
                raise ValueError("sources")
            for name, entry in sources_cfg.items():
                if name not in SOURCE_NAMES:
                    continue
                if isinstance(entry, bool):
                    enabled[name] = entry
                elif isinstance(entry, dict):
                    if "enabled" in entry:
                        if not isinstance(entry["enabled"], bool):
                            raise ValueError(f"sources.{name}.enabled")
                        enabled[name] = entry["enabled"]
                    if "path" in entry and entry["path"] is not None:
                        if not isinstance(entry["path"], str) or not entry["path"].strip():
                            raise ValueError(f"sources.{name}.path")
                        paths[_PATH_KEYS[name]] = expand_path(entry["path"]).absolute()
                else:
                    raise ValueError(f"sources.{name}")

        for name, key in _PATH_KEYS.items():
            if key not in overrides:
                continue
            raw = overrides[key]
            if raw is None:
                continue
            if raw is False:
                enabled[name] = False
            elif isinstance(raw, str) and raw.strip():
                paths[key] = expand_path(raw).absolute()
            else:
                raise ValueError(key)

        values.update(paths)
        values["sources_enabled"] = enabled
        saved = overrides.get("discovered_paths")
        if isinstance(saved, dict):
            values["discovered_paths"] = saved
        return cls(data_path, **values)




_ENV_KEYS = {
    "claude": ("CLAUDE_CONFIG_DIR",),
    "claude_desktop": (),
    "codex": ("CODEX_HOME",),
    "opencode": ("OPENCODE_DB", "XDG_DATA_HOME", "OPENCODE_DISABLE_CHANNEL_DB"),
}
_TOOL_NAMES = {
    "claude": "Claude Code", "claude_desktop": "Claude Desktop Code",
    "codex": "Codex", "opencode": "OpenCode",
}
CODEX_ROLLOUT_ID = re.compile(r"[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$", re.IGNORECASE)
_FILE_PATTERNS = {
    "claude": ("projects/*/*.jsonl", "projects/*/*/subagents/agent-*.jsonl"),
    "claude_desktop": ("*/claude-code-sessions/*/*/local_*.json",),
    "codex": ("sessions/*/*/*/rollout-*.jsonl", "sessions/*/*/*/rollout-*.jsonl.zst",
              "archived_sessions/rollout-*.jsonl", "archived_sessions/rollout-*.jsonl.zst"),
}


def _walk(path, parts, errors):
    """Walk fixed-depth source layouts and retain lookup failures that Path.glob can hide."""
    pattern, *rest = parts
    try:
        if "*" not in pattern:
            entries = (path / pattern,)
        else:
            with os.scandir(path) as directory:
                entries = [Path(entry.path) for entry in directory if fnmatch(entry.name, pattern)
                           and (not rest or entry.is_dir(follow_symlinks=False)
                                and not entry.is_junction())]
        for entry in entries:
            if rest:
                yield from _walk(entry, rest, errors)
            else:
                try:
                    if S_ISREG(entry.stat().st_mode):
                        yield entry
                except FileNotFoundError:
                    continue
                except OSError as exc:
                    errors.append(type(exc).__name__)
    except FileNotFoundError:
        return
    except OSError as exc:
        errors.append(type(exc).__name__)


def _matches(root, patterns, errors):
    for pattern in patterns:
        yield from _walk(root, pattern.split("/"), errors)


def session_files(root, name):
    """Enumerate the same file layouts as discovery."""
    for pattern in _FILE_PATTERNS[name]:
        yield from root.glob(pattern)


def _windows_candidates(name, errors):
    local = _local_appdata()
    roaming = Path(os.environ.get("APPDATA") or _user_profile() / "AppData" / "Roaming")
    if name == "claude_desktop":
        yield local / "Claude-Data"
        yield roaming / "Claude-Data"
        yield roaming / "Claude"
        yield local / "Claude"
        patterns = ("Claude_*", "Anthropic*Claude*")
        leaves = ("Claude-Data", "Claude")
    else:
        yield local / "Codex"
        yield roaming / "Codex"
        patterns = ("OpenAI.Codex_*", "OpenAI.CodexPrimaryRuntime.*", "OpenAI.CodexPrimaryRuntime_*")
        leaves = (".codex", "Codex", "OpenAI/Codex")

    parents = [local / "Packages"]
    if name == "codex":
        parents.append(local / "OpenAI")
    for parent in parents:
        try:
            with os.scandir(parent) as entries:
                packages = sorted((Path(entry.path) for entry in entries
                                   if any(fnmatch(entry.name, pattern) for pattern in patterns)
                                   and entry.is_dir()), key=os.path.normcase)
        except FileNotFoundError:
            continue
        except OSError as exc:
            errors.append(_report(parent, "default lookup", "unreadable", type(exc).__name__))
            continue
        for package in packages:
            # A package/cache is evidence that the desktop app exists. It is only
            # a usable home if one of these locations contains the expected files.
            for relative in ("", "LocalState", "RoamingState", "LocalCache/Local", "LocalCache/Roaming"):
                base = package / relative
                yield base
                for leaf in leaves:
                    yield base / leaf
                    if name == "codex" and leaf != ".codex":
                        yield base / leaf / ".codex"


def _opencode_defaults(root):
    yield root / "opencode.db"
    try:
        with os.scandir(root) as entries:
            yield from sorted((Path(entry.path) for entry in entries
                               if fnmatch(entry.name, "opencode-*.db")), key=os.path.normcase)
    except FileNotFoundError:
        pass
    except OSError:
        # The primary DB candidate will report an inaccessible data directory.
        pass


def _candidates(config, name, errors):
    explicit = getattr(config, _PATH_KEYS[name])
    if explicit is not None:
        yield explicit, "config"
    if name in ("claude", "codex"):
        key = _ENV_KEYS[name][0]
        if raw := os.environ.get(key):
            yield expand_path(raw), f"env:{key}"
    if name == "opencode":
        xdg = os.environ.get("XDG_DATA_HOME")
        root = (expand_path(xdg) if xdg else _user_profile() / ".local" / "share") / "opencode"
        if raw := os.environ.get("OPENCODE_DB"):
            path = expand_path(raw)
            yield root / path, "env:OPENCODE_DB"
        if os.environ.get("OPENCODE_DISABLE_CHANNEL_DB") in {"1", "true"}:
            yield root / "opencode.db", "env:OPENCODE_DISABLE_CHANNEL_DB"
        if xdg:
            for path in _opencode_defaults(root):
                yield path, "env:XDG_DATA_HOME"

    saved = config.discovered_paths.get(name)
    live_keys = _ENV_KEYS[name]
    if (isinstance(saved, dict) and saved.get("origin") in {f"env:{var}" for var in _ENV_KEYS[name]}
            and isinstance(saved.get("path"), str) and not any(os.environ.get(var) for var in live_keys)):
        yield expand_path(saved["path"]), saved["origin"]

    if name == "claude":
        yield _user_profile() / ".claude", "default"
    elif name == "codex":
        yield _user_profile() / ".codex", "default"
    elif name == "opencode":
        for path in _opencode_defaults(_user_profile() / ".local" / "share" / "opencode"):
            yield path, "default"
    if name in ("claude_desktop", "codex"):
        for path in _windows_candidates(name, errors):
            yield path, "default"


def _report(path, origin, status, detail, count=0, newest=None, **extra):
    return dict(path=os.path.abspath(path), origin=origin, status=status, detail=detail,
                session_count=count, newest_at=iso_local(newest) if newest is not None else None, **extra)


def _json_header(path, name):
    compressed = path.name.endswith(".zst")
    if compressed and zstd is None:
        raise ValueError("compressed rollouts require Python 3.14 or later")
    opener = zstd.open if compressed else open
    # Full parsing stays in the collector. Read as little as possible to
    # establish whether the candidate is usable and bound malformed log probes.
    limit = 131072
    with opener(path, "rb") as stream:
        if name == "claude_desktop":
            prefix = stream.read(limit + 1)
            if not prefix.strip():
                return False
            if len(prefix) > limit and prefix.removeprefix(b"\xef\xbb\xbf").lstrip().startswith(b"{"):
                return True
            row = json.loads(prefix)
            if isinstance(row, dict) and row.get("sessionId") and row.get("cliSessionId"):
                return True
            raise ValueError("unrecognised desktop session metadata")

        remaining = limit
        saw_record = False
        while remaining > 0:
            line = stream.readline(remaining + 1)
            if not line:
                break
            remaining -= len(line)
            if not line.strip() or line.strip() == b"{":
                continue
            saw_record = True
            if remaining < 0 and line.removeprefix(b"\xef\xbb\xbf").lstrip().startswith(b"{"):
                return True
            try:
                row = json.loads(line)
            except (ValueError, UnicodeError):
                continue
            if (isinstance(row, dict) and isinstance(row.get("type"), str)
                    and (name != "codex" or isinstance(row.get("payload"), dict))):
                return True
    if saw_record:
        raise ValueError("no recognised JSONL records in file header")
    return False


def _probe_files(name, path, origin):
    if not S_ISDIR(path.stat().st_mode):
        return _report(path, origin, "unreadable", "expected a directory")
    errors = []
    sessions = set()
    newest = None
    for candidate in _matches(path, _FILE_PATTERNS[name], errors):
        try:
            if _json_header(candidate, name):
                stamp = candidate.stat().st_mtime
                newest = stamp if newest is None else max(stamp, newest)
                key = candidate
                if name == "codex":
                    stem = candidate.name.removesuffix(".zst").removesuffix(".jsonl")
                    native = CODEX_ROLLOUT_ID.search(stem)
                    key = native[0].lower() if native else stem
                sessions.add(key)
        except FileNotFoundError:
            continue  # A live log can move during discovery.
        except (json.JSONDecodeError, UnicodeError):
            errors.append("invalid JSON")
        except (OSError, EOFError, getattr(zstd, "ZstdError", EOFError)) as exc:
            errors.append(type(exc).__name__)
        except ValueError as exc:
            errors.append(str(exc))
    count = len(sessions)
    extra = {}
    if name == "claude_desktop":
        extra["usage_file_count"] = sum(1 for _ in _matches(path, ("*/plan-usage-history.json",), errors))
    elif name == "claude":
        extra["live_file_count"] = sum(file.stem.isdecimal() for file in _matches(path, ("sessions/*.json",), errors))
    elif name == "codex":
        extra["session_index_present"] = any(_matches(path, ("session_index.jsonl",), errors))
    if errors:
        return _report(path, origin, "unreadable", "; ".join(dict.fromkeys(errors)), count, newest, **extra)
    return _report(path, origin, "found" if count else "empty",
                   "usable session files" if count else "no session files", count, newest, **extra)


def opencode_schema(db):
    """Return the tables and message columns supported by both discovery and harvesting."""
    def columns(table):
        return {row[1] for row in db.execute(f"PRAGMA table_info({table})")}

    for sessions, messages in (("session", "message"), ("session_v2", "session_message")):
        fields = columns(messages)
        if not fields:
            continue
        parts = columns("part")
        if ({"id", "time_updated"} <= columns(sessions)
                and {"id", "session_id", "time_created", "data"} <= fields
                and (not parts or {"session_id", "data"} <= parts)):
            return sessions, messages, fields, parts
    return None


def _probe_opencode(path, origin):
    if path.name == ":memory:":
        return _report(path, origin, "unreadable", "OpenCode is configured to use an in-memory database")
    try:
        mode = path.stat().st_mode
    except FileNotFoundError:
        errors = []
        legacy = sum(1 for _ in _matches(path.parent, ("storage/session/*/*.json",), errors))
        if legacy or errors:
            return _report(path, origin, "unreadable",
                           "legacy storage/session JSON requires migration to SQLite" if legacy else errors[0],
                           legacy_session_count=legacy)
        if S_ISDIR(path.parent.stat().st_mode):
            return _report(path, origin, "empty", "data directory exists but database is missing")
        raise
    if not S_ISREG(mode):
        return _report(path, origin, "unreadable", "expected a SQLite file")
    with closing(sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True, timeout=1)) as db:
        version = db.execute("PRAGMA user_version").fetchone()[0]
        schema = opencode_schema(db)
        if schema is None:
            return _report(path, origin, "unreadable", f"OpenCode DB schema not recognised (user_version {version})",
                           schema_version=version)
        sessions, messages, _, _ = schema
        count, newest = db.execute(f"SELECT COUNT(*), MAX(time_updated) FROM {sessions}").fetchone()
    return _report(path, origin, "found" if count else "empty",
                   "usable SQLite schema" if count else "no sessions in database",
                   count, newest / 1000 if newest is not None else None,
                   schema_version=version, schema=f"{sessions}/{messages}")


def _probe(name, path, origin):
    try:
        if name == "opencode":
            return _probe_opencode(path, origin)
        return _probe_files(name, path, origin)
    except FileNotFoundError:
        return _report(path, origin, "not_installed", "path does not exist")
    except (OSError, sqlite3.Error, TypeError, ValueError, OverflowError) as exc:
        return _report(path, origin, "unreadable", type(exc).__name__)


def probe_source(config: Config, name: str) -> dict:
    lookups = []
    checked = []
    seen = set()
    enabled = config.source_enabled(name)
    for path, origin in _candidates(config, name, lookups):
        key = os.path.normcase(os.path.abspath(path))
        if key in seen:
            continue
        seen.add(key)
        if not enabled:
            checked.append(_report(path, origin, "disabled", "disabled in config"))
            break
        checked.append(_probe(name, path, origin))

    strict = {"config", "env:CLAUDE_CONFIG_DIR", "env:CODEX_HOME", "env:OPENCODE_DB",
              "env:OPENCODE_DISABLE_CHANNEL_DB"}
    if not enabled or checked[0]["origin"] in strict:
        selected = checked[0]
    else:
        # An XDG/channel candidate is a usable preference when present. Among
        # fallbacks prefer a working store over a leftover empty app directory.
        candidates = [item for item in checked if item["origin"].startswith("env:")]
        selected = next((item for item in candidates if item["status"] in ("found", "unreadable")), None)
        if selected is None:
            status_order = ("found", "unreadable", "empty", "not_installed")
            selected = min(checked, key=lambda item: status_order.index(item["status"]))
        if selected["status"] == "not_installed" and lookups:
            selected.update(status="unreadable",
                            detail="could not inspect Windows package locations; see candidate details")
    status = selected["status"]
    tool = _TOOL_NAMES[name]
    hint = {
        "found": "Session data is readable.",
        "empty": f"Run one local {tool} task, then check again.",
        "not_installed": f"If you use {tool}, check your Windows/WSL profile and set {_PATH_KEYS[name]} in config.json.",
        "unreadable": f"Check the {tool} path, permissions and format, then run hqlive sources again.",
        "disabled": "Enable this source in config.json to collect it.",
    }[status]
    if "require Python" in selected["detail"]:
        hint = "Install Python 3.14 or later and pass its interpreter to the installer with -PythonExe."
    elif name == "opencode" and ("schema not recognised" in selected["detail"] or "requires migration" in selected["detail"]):
        hint = "Use OpenCode to migrate the data to a supported SQLite schema, then rerun discovery."
    elif name == "claude_desktop":
        if status == "found":
            hint = "Desktop metadata needs matching Claude Code transcripts to produce a linked run."
        elif status == "empty" and selected.get("usage_file_count"):
            hint = "Only quota files were found. Run a local Code task in Claude Desktop to create session metadata."
    for item in [*checked, *lookups]:
        item["selected"] = item is selected
        item["decision"] = ("Selected by source precedence and availability" if item is selected else
                            "Skipped because the source is disabled" if not enabled else
                            "Candidate lookup failed" if item in lookups else
                            "Another candidate had precedence or usable data")
    return dict(selected, name=name, hint=hint, candidates=[*checked, *lookups])


def probe_sources(config: Config) -> dict[str, dict]:
    probed = {name: probe_source(config, name) for name in SOURCE_NAMES}
    path = config.data / "limits.json"
    try:
        path.stat()
        if not isinstance(read_json(path, None), dict):
            probed["statusline"] = _report(path, "data", "unreadable", "invalid JSON object")
        else:
            probed["statusline"] = _report(path, "data", "available", "ok")
    except FileNotFoundError:
        probed["statusline"] = _report(path, "data", "absent", "optional")
    except (OSError, ValueError) as exc:
        probed["statusline"] = _report(path, "data", "unreadable", type(exc).__name__)
    return probed
