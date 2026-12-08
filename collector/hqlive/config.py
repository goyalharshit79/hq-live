import os
import sqlite3
from contextlib import closing
from dataclasses import dataclass, field
from pathlib import Path

from .util import read_json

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

    def source_enabled(self, name: str) -> bool:
        if name not in SOURCE_NAMES:
            return True
        return bool(self.sources_enabled.get(name, True))

    def resolve_source(self, name: str) -> tuple[bool, Path, str]:
        enabled = self.source_enabled(name)
        explicit = getattr(self, _PATH_KEYS[name])
        if explicit is not None:
            return enabled, explicit, "config"
        if name == "claude":
            env_val = os.environ.get("CLAUDE_CONFIG_DIR", "").strip()
            if env_val:
                return enabled, expand_path(env_val), "env:CLAUDE_CONFIG_DIR"
            return enabled, _user_profile() / ".claude", "default"
        if name == "codex":
            env_val = os.environ.get("CODEX_HOME", "").strip()
            if env_val:
                return enabled, expand_path(env_val), "env:CODEX_HOME"
            return enabled, _user_profile() / ".codex", "default"
        if name == "claude_desktop":
            return enabled, _local_appdata() / "Claude-Data", "default"
        if name == "opencode":
            default_db = _user_profile() / ".local" / "share" / "opencode" / "opencode.db"
            xdg = os.environ.get("XDG_DATA_HOME", "").strip()
            if xdg:
                xdg_db = expand_path(xdg) / "opencode" / "opencode.db"
                if xdg_db.exists():
                    return enabled, xdg_db, "env:XDG_DATA_HOME"
                if default_db.exists():
                    return enabled, default_db, "default"
                return enabled, xdg_db, "env:XDG_DATA_HOME"
            return enabled, default_db, "default"
        raise KeyError(name)

    def resolved_path(self, name: str) -> Path:
        return self.resolve_source(name)[1]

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
                        paths[_PATH_KEYS[name]] = expand_path(entry["path"])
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
                paths[key] = expand_path(raw)
            else:
                raise ValueError(key)

        values.update(paths)
        values["sources_enabled"] = enabled
        return cls(data_path, **values)


def _has_claude_transcripts(projects: Path) -> tuple[bool, str | None]:
    try:
        with os.scandir(projects) as entries:
            for entry in entries:
                if not entry.is_dir(follow_symlinks=False):
                    continue
                with os.scandir(entry.path) as files:
                    for item in files:
                        if item.name.endswith(".jsonl") and item.is_file():
                            return True, None
    except OSError as exc:
        return False, type(exc).__name__
    return False, None


def _has_codex_rollouts(sessions: Path) -> tuple[bool, str | None]:
    try:
        with os.scandir(sessions) as years:
            for year in years:
                if not year.is_dir(follow_symlinks=False):
                    continue
                with os.scandir(year.path) as months:
                    for month in months:
                        if not month.is_dir(follow_symlinks=False):
                            continue
                        with os.scandir(month.path) as days:
                            for day in days:
                                if not day.is_dir(follow_symlinks=False):
                                    continue
                                with os.scandir(day.path) as files:
                                    for item in files:
                                        if item.name.startswith("rollout-") and (
                                                item.name.endswith(".jsonl") or item.name.endswith(".jsonl.zst")):
                                            return True, None
    except OSError as exc:
        return False, type(exc).__name__
    return False, None


def _has_desktop_data(root: Path) -> tuple[bool, str | None]:
    try:
        with os.scandir(root) as accounts:
            for account in accounts:
                if not account.is_dir(follow_symlinks=False):
                    continue
                acct = Path(account.path)
                if (acct / "plan-usage-history.json").is_file():
                    return True, None
                ccs = acct / "claude-code-sessions"
                if ccs.is_dir():
                    with os.scandir(ccs) as orgs:
                        for org in orgs:
                            if not org.is_dir(follow_symlinks=False):
                                continue
                            with os.scandir(org.path) as workspaces:
                                for ws in workspaces:
                                    if not ws.is_dir(follow_symlinks=False):
                                        continue
                                    with os.scandir(ws.path) as files:
                                        for item in files:
                                            if item.name.startswith("local_") and item.name.endswith(".json"):
                                                return True, None
    except OSError as exc:
        return False, type(exc).__name__
    return False, None


def _probe_directory(path: Path) -> tuple[str, str]:
    try:
        with os.scandir(path):
            return "ok", ""
    except FileNotFoundError:
        return "absent", "not found"
    except NotADirectoryError:
        return "unreadable", "expected directory"
    except OSError as exc:
        return "unreadable", type(exc).__name__


def probe_source(config: Config, name: str) -> dict:
    enabled, path, origin = config.resolve_source(name)
    if not enabled:
        return {"name": name, "status": "disabled", "path": str(path), "origin": origin, "detail": "disabled in config"}

    if name == "claude":
        state, detail = _probe_directory(path)
        if state != "ok":
            return {"name": name, "status": state, "path": str(path), "origin": origin, "detail": detail}
        projects = path / "projects"
        p_state, p_detail = _probe_directory(projects)
        if p_state != "ok":
            detail = "no transcripts directory" if p_state == "absent" else p_detail
            return {"name": name, "status": p_state, "path": str(projects), "origin": origin, "detail": detail}
        found, err = _has_claude_transcripts(projects)
        if err:
            return {"name": name, "status": "unreadable", "path": str(projects), "origin": origin, "detail": err}
        if not found:
            return {"name": name, "status": "absent", "path": str(projects), "origin": origin,
                    "detail": "no transcripts found"}
        return {"name": name, "status": "available", "path": str(projects), "origin": origin, "detail": "ok"}

    if name == "claude_desktop":
        state, detail = _probe_directory(path)
        if state != "ok":
            return {"name": name, "status": state, "path": str(path), "origin": origin, "detail": detail}
        found, err = _has_desktop_data(path)
        if err:
            return {"name": name, "status": "unreadable", "path": str(path), "origin": origin, "detail": err}
        if not found:
            return {"name": name, "status": "absent", "path": str(path), "origin": origin,
                    "detail": "no desktop session or usage files found"}
        return {"name": name, "status": "available", "path": str(path), "origin": origin, "detail": "ok"}

    if name == "codex":
        state, detail = _probe_directory(path)
        if state != "ok":
            return {"name": name, "status": state, "path": str(path), "origin": origin, "detail": detail}
        sessions = path / "sessions"
        s_state, s_detail = _probe_directory(sessions)
        if s_state != "ok":
            detail = "no sessions directory" if s_state == "absent" else s_detail
            return {"name": name, "status": s_state, "path": str(sessions), "origin": origin, "detail": detail}
        found, err = _has_codex_rollouts(sessions)
        if err:
            return {"name": name, "status": "unreadable", "path": str(sessions), "origin": origin, "detail": err}
        if not found:
            return {"name": name, "status": "absent", "path": str(sessions), "origin": origin,
                    "detail": "no rollout files found"}
        return {"name": name, "status": "available", "path": str(sessions), "origin": origin, "detail": "ok"}

    if name == "opencode":
        try:
            path.stat()
        except FileNotFoundError:
            return {"name": name, "status": "absent", "path": str(path), "origin": origin, "detail": "not found"}
        except OSError as exc:
            return {"name": name, "status": "unreadable", "path": str(path), "origin": origin,
                    "detail": type(exc).__name__}
        if path.is_dir():
            return {"name": name, "status": "unreadable", "path": str(path), "origin": origin,
                    "detail": "expected SQLite file"}
        try:
            with closing(sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True, timeout=1)) as db:
                db.execute("SELECT 1 FROM sqlite_master LIMIT 1").fetchall()
        except (OSError, sqlite3.Error) as exc:
            return {"name": name, "status": "unreadable", "path": str(path), "origin": origin,
                    "detail": type(exc).__name__}
        return {"name": name, "status": "available", "path": str(path), "origin": origin, "detail": "ok"}

    raise KeyError(name)


def probe_sources(config: Config) -> dict[str, dict]:
    probed = {name: probe_source(config, name) for name in SOURCE_NAMES}
    statusline_path = config.data / "limits.json"
    try:
        statusline_path.stat()
        data = read_json(statusline_path, None)
        if not isinstance(data, dict):
            probed["statusline"] = {"name": "statusline", "status": "unreadable", "path": str(statusline_path),
                                    "origin": "data", "detail": "invalid JSON object"}
        else:
            probed["statusline"] = {"name": "statusline", "status": "available", "path": str(statusline_path),
                                    "origin": "data", "detail": "ok"}
    except FileNotFoundError:
        probed["statusline"] = {"name": "statusline", "status": "absent", "path": str(statusline_path),
                                "origin": "data", "detail": "optional"}
    except (OSError, ValueError) as exc:
        probed["statusline"] = {"name": "statusline", "status": "unreadable", "path": str(statusline_path),
                                "origin": "data", "detail": type(exc).__name__}
    return probed
