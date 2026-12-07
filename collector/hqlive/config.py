import os
from dataclasses import dataclass
from pathlib import Path

from .util import read_json


@dataclass(frozen=True)
class Config:
    data: Path
    machine: str = "A"
    collect_interval_s: int = 15
    pull_interval_s: int = 30
    running_window_s: int = 90
    waiting_max_idle_s: int = 7200
    history_days: int = 14
    b_host: str = "worker"
    b_remote_snapshot: str = "D:/HQ/live/agents-B.json"
    hub_projects_json: Path = Path(r"E:\HQ\projects.json")
    recall_ledger_summary_json: Path = Path(r"E:\HQ\recall-ledger-summary.json")
    recall_ledger_csv: Path = Path(r"E:\HQ\recall-ledger.csv")
    recall_ledger_html: Path = Path(r"E:\HQ\recall-ledger.html")
    claude_home: Path = Path(r"%USERPROFILE%\.claude")
    codex_home: Path = Path(r"%USERPROFILE%\.codex")
    opencode_db: Path = Path(r"%USERPROFILE%\.local\share\opencode\opencode.db")
    jobs_dir: Path = Path(r"%USERPROFILE%\worker-jobs")
    orchestrator_home: Path = Path(r"%USERPROFILE%\.agent-orchestrator")
    claude_desktop_data: Path = Path(r"%LOCALAPPDATA%\Claude-Data")

    @classmethod
    def load(cls, data=None, machine=None):
        if data is None:
            data = Path(r"D:\HQ\live" if machine == "B" else r"E:\HQ\live")
        baseline = cls(data)
        overrides = read_json(data / "config.json", {})
        values = {}
        for key, default in vars(baseline).items():
            if key == "data":
                continue
            value = overrides.get(key, default)
            if isinstance(default, Path):
                raw = str(value).replace("%USERPROFILE%", str(Path.home()))
                values[key] = Path(os.path.expanduser(os.path.expandvars(raw)))
            elif isinstance(default, int):
                if type(value) is not int or value <= 0:
                    raise ValueError(key)
                values[key] = value
            else:
                values[key] = value
        values["machine"] = machine or values["machine"]
        if values["machine"] not in ("A", "B"):
            raise ValueError("machine")
        return cls(data, **values)
