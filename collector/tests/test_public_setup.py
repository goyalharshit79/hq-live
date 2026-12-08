import json
import os
import socket
import sqlite3
import subprocess
import sys
import urllib.request
from datetime import timedelta
from pathlib import Path

import pytest

from hqlive.cli import collect, main
from hqlive.config import Config, probe_sources
from hqlive.util import local_time, writer_lock

from test_collector import by_id, jsonl, records, stamp, write_json


@pytest.fixture
def isolated_env(tmp_path, monkeypatch):
    profile = tmp_path / "profile"
    local_app = tmp_path / "localappdata"
    profile.mkdir()
    local_app.mkdir()
    monkeypatch.setenv("USERPROFILE", str(profile))
    monkeypatch.setenv("LOCALAPPDATA", str(local_app))
    monkeypatch.delenv("CLAUDE_CONFIG_DIR", raising=False)
    monkeypatch.delenv("CODEX_HOME", raising=False)
    monkeypatch.delenv("XDG_DATA_HOME", raising=False)
    return profile, local_app


def test_discovery_precedence_and_input_probing(isolated_env, tmp_path, monkeypatch):
    profile, local_app = isolated_env
    data = tmp_path / "data"

    # Default paths when env vars and config overrides are unset.
    cfg = Config.load(data)
    assert cfg.resolved_path("claude") == profile / ".claude"
    assert cfg.resolved_path("codex") == profile / ".codex"
    assert cfg.resolved_path("claude_desktop") == local_app / "Claude-Data"
    assert cfg.resolved_path("opencode") == profile / ".local" / "share" / "opencode" / "opencode.db"

    # A .claude directory with only settings.json does NOT establish transcripts exist.
    write_json(profile / ".claude" / "settings.json", {"theme": "dark"})
    probed = probe_sources(cfg)
    assert probed["claude"]["status"] == "absent"
    assert probed["codex"]["status"] == "absent"
    assert probed["claude_desktop"]["status"] == "absent"
    assert probed["opencode"]["status"] == "absent"

    # Environment overrides beat %USERPROFILE% defaults.
    env_claude = tmp_path / "env-claude"
    env_codex = tmp_path / "env-codex"
    xdg_data = tmp_path / "xdg"
    monkeypatch.setenv("CLAUDE_CONFIG_DIR", str(env_claude))
    monkeypatch.setenv("CODEX_HOME", str(env_codex))
    monkeypatch.setenv("XDG_DATA_HOME", str(xdg_data))
    assert cfg.resolved_path("claude") == env_claude
    assert cfg.resolved_path("codex") == env_codex
    assert cfg.resolved_path("opencode") == xdg_data / "opencode" / "opencode.db"

    # Explicit config paths win over env vars.
    cfg_claude = tmp_path / "cfg-claude"
    cfg_codex = tmp_path / "cfg-codex"
    cfg_oc = tmp_path / "cfg-oc.db"
    cfg_desk = tmp_path / "cfg-desktop"
    write_json(data / "config.json", {
        "claude_home": str(cfg_claude),
        "codex_home": str(cfg_codex),
        "opencode_db": str(cfg_oc),
        "claude_desktop_data": str(cfg_desk),
    })
    loaded = Config.load(data)
    assert loaded.resolved_path("claude") == cfg_claude
    assert loaded.resolved_path("codex") == cfg_codex
    assert loaded.resolved_path("opencode") == cfg_oc
    assert loaded.resolved_path("claude_desktop") == cfg_desk


def test_zero_tools_healthy_and_later_source_appearance(isolated_env, tmp_path, capsys):
    profile, _ = isolated_env
    data = tmp_path / "data"

    assert main(["init", "--data", str(data)]) == 0
    assert (data / "config.json").is_file()
    capsys.readouterr()

    assert main(["run", "--once", "--data", str(data)]) == 0
    assert (data / "agents.json").is_file()
    assert (data / "usage.sqlite").is_file()
    assert not (data / "agents-A.json").exists()
    assert not (data / "agents-B.json").exists()
    assert not (data / "pulled").exists()
    capsys.readouterr()

    assert main(["doctor", "--data", str(data), "--json"]) == 0
    report = json.loads(capsys.readouterr().out)
    assert report["ok"] is True
    assert report["machine"] == "local"
    assert report["sources"]["claude"]["status"] == "absent"
    assert report["database"]["status"] == "ok"

    # A tool installed later appears automatically without re-running init.
    human, call, answer, _ = records("claude.jsonl")
    stamp([human, call, answer], local_time())
    session_file = profile / ".claude" / "projects" / "demo" / f"{human['sessionId']}.jsonl"
    jsonl(session_file, [human, call, answer])

    assert main(["collect", "--data", str(data)]) == 0
    snap = json.loads((data / "agents.json").read_bytes())
    assert f"claude:local:{human['sessionId']}" in by_id(snap)
    capsys.readouterr()
    assert main(["doctor", "--data", str(data), "--json"]) == 0
    report = json.loads(capsys.readouterr().out)
    assert report["sources"]["claude"]["status"] == "available"


def test_explicit_disable_gates_sources_and_enrichments(isolated_env, tmp_path):
    profile, local_app = isolated_env
    data = tmp_path / "data"
    now = local_time()

    # Seed Claude, Desktop usage + side session, Codex + companion job, and OpenCode.
    human, call, answer, _ = records("claude.jsonl")
    stamp([human, call, answer], now)
    jsonl(profile / ".claude" / "projects" / "demo" / f"{human['sessionId']}.jsonl", [human, call, answer])
    write_json(local_app / "Claude-Data" / "acct" / "plan-usage-history.json", {
        "samples": [{"t": int(now.timestamp() * 1000), "u": {"fh": 50}}],
    })
    meta, *_ = records("codex.jsonl")
    stamp([meta], now)
    thread = meta["payload"]["id"]
    jsonl(profile / ".codex" / "sessions" / "2026" / "01" / "02" / f"rollout-{thread}.jsonl", [meta])
    jobs_dir = profile / ".claude" / "plugins" / "data" / "codex-openai-codex" / "state" / "scope" / "jobs"
    write_json(jobs_dir / "task-1.json", {
        "sessionId": human["sessionId"], "threadId": thread, "createdAt": now.isoformat(),
        "request": {"prompt": "companion task"},
    })
    with sqlite3.connect(profile / ".local" / "share" / "opencode" / "opencode.db"
                         if (profile / ".local" / "share" / "opencode").mkdir(parents=True, exist_ok=True) or True
                         else tmp_path / "x.db") as db:
        db.execute("CREATE TABLE session(id TEXT PRIMARY KEY, time_created INTEGER, time_updated INTEGER)")
        db.execute("CREATE TABLE message(id TEXT PRIMARY KEY, session_id TEXT, time_created INTEGER, data TEXT)")
        ms = int(now.timestamp() * 1000)
        db.execute("INSERT INTO session VALUES ('s1', ?, ?)", (ms, ms))

    # Disable claude, claude_desktop, and opencode; keep only codex.
    write_json(data / "config.json", {
        "sources": {"claude": False, "claude_desktop": False, "codex": True, "opencode": False},
    })
    cfg = Config.load(data)
    probed = probe_sources(cfg)
    assert probed["claude"]["status"] == "disabled"
    assert probed["claude_desktop"]["status"] == "disabled"
    assert probed["opencode"]["status"] == "disabled"
    assert probed["codex"]["status"] == "available"

    hb, _ = collect(cfg)
    assert hb["errors"] == []
    assert hb["sources"]["claude"] == "disabled"
    assert hb["sources"]["opencode"] == "disabled"
    snap = json.loads((data / "agents.json").read_bytes())
    runs = by_id(snap)
    assert set(runs) == {f"codex:local:{thread}"}
    # Companion job scan is gated when claude is disabled: no parent link to claude.
    assert runs[f"codex:local:{thread}"]["parent_id"] is None
    # Desktop usage is gated when claude_desktop is disabled: no claude limits.
    assert "claude" not in snap["limits"]


def test_idempotent_init_preserves_user_edits_and_rejects_invalid_config(isolated_env, tmp_path):
    data = tmp_path / "data"
    assert main(["init", "--data", str(data)]) == 0
    cfg_path = data / "config.json"
    edited = json.loads(cfg_path.read_text(encoding="utf-8"))
    edited["collect_interval_s"] = 45
    cfg_path.write_text(json.dumps(edited, indent=2), encoding="utf-8")

    assert main(["init", "--data", str(data)]) == 0
    assert json.loads(cfg_path.read_text(encoding="utf-8"))["collect_interval_s"] == 45

    cfg_path.write_text("{not valid json", encoding="utf-8")
    assert main(["init", "--data", str(data)]) == 1
    assert cfg_path.read_text(encoding="utf-8") == "{not valid json"


def test_doctor_readonly_uninitialized_stale_invalid_and_unreadable(isolated_env, tmp_path, capsys):
    uninit = tmp_path / "never-initialized"
    assert main(["doctor", "--data", str(uninit), "--json"]) == 1
    report = json.loads(capsys.readouterr().out)
    assert report["ok"] is False
    assert not uninit.exists()
    assert not (uninit / "usage.sqlite").exists()

    data = tmp_path / "data"
    assert main(["init", "--data", str(data)]) == 0
    assert main(["run", "--once", "--data", str(data)]) == 0
    capsys.readouterr()

    # Stale heartbeat -> nonzero.
    snap_path = data / "agents.json"
    snap = json.loads(snap_path.read_bytes())
    old_stamp = (local_time() - timedelta(minutes=10)).isoformat(timespec="milliseconds")
    snap["heartbeats"]["local"]["last_pass"] = old_stamp
    snap_path.write_text(json.dumps(snap), encoding="utf-8")
    assert main(["doctor", "--data", str(data), "--json"]) == 1
    report = json.loads(capsys.readouterr().out)
    assert report["snapshot"]["status"] == "stale"

    # Invalid schema -> nonzero.
    snap["schema"] = 99
    snap_path.write_text(json.dumps(snap), encoding="utf-8")
    assert main(["doctor", "--data", str(data), "--json"]) == 1
    report = json.loads(capsys.readouterr().out)
    assert report["snapshot"]["status"] == "invalid"

    # Restore fresh snapshot, then point opencode_db at a directory (unreadable enabled source).
    assert main(["run", "--once", "--data", str(data)]) == 0
    bad_db = tmp_path / "not-a-db-dir"
    bad_db.mkdir()
    write_json(data / "config.json", {"opencode_db": str(bad_db)})
    capsys.readouterr()
    assert main(["doctor", "--data", str(data), "--json"]) == 1
    report = json.loads(capsys.readouterr().out)
    assert report["sources"]["opencode"]["status"] == "unreadable"


def test_competing_collector_processes_serialize_and_preserve_data(isolated_env, tmp_path):
    data = tmp_path / "data"
    assert main(["init", "--data", str(data)]) == 0
    assert main(["run", "--once", "--data", str(data)]) == 0
    before_bytes = (data / "agents.json").read_bytes()

    script = """
import sys
from pathlib import Path
from hqlive.cli import collect
from hqlive.config import Config

print("waiting", flush=True)
cfg = Config.load(Path(sys.argv[1]))
collect(cfg)
print("done", flush=True)
"""
    env = dict(os.environ, PYTHONPATH=str(Path(__file__).resolve().parents[1]))
    with writer_lock(data):
        child = subprocess.Popen([sys.executable, "-c", script, str(data)],
                                 env=env, stdout=subprocess.PIPE, text=True)
        try:
            assert child.stdout.readline().strip() == "waiting"
            with pytest.raises(subprocess.TimeoutExpired):
                child.wait(timeout=0.25)
            # While we hold the lock, existing snapshot remains intact.
            assert (data / "agents.json").read_bytes() == before_bytes
        except BaseException:
            child.kill()
            child.communicate(timeout=5)
            raise
    with child:
        out, _ = child.communicate(timeout=10)
        assert child.returncode == 0
        assert "done" in out
    assert json.loads((data / "agents.json").read_bytes())["schema"] == 1


def test_default_collection_never_uses_network_or_subprocesses(isolated_env, tmp_path, monkeypatch):
    profile, _ = isolated_env
    data = tmp_path / "data"
    human, call, answer, _ = records("claude.jsonl")
    stamp([human, call, answer], local_time())
    jsonl(profile / ".claude" / "projects" / "demo" / f"{human['sessionId']}.jsonl", [human, call, answer])

    def forbid(*_args, **_kwargs):
        pytest.fail("default collection must not make outbound network calls or launch subprocesses")

    monkeypatch.setattr(socket, "create_connection", forbid)
    monkeypatch.setattr(urllib.request, "urlopen", forbid)
    monkeypatch.setattr(subprocess, "run", forbid)
    monkeypatch.setattr(subprocess, "Popen", forbid)

    assert main(["init", "--data", str(data)]) == 0
    assert main(["run", "--once", "--data", str(data)]) == 0
    assert main(["doctor", "--data", str(data), "--json"]) == 0


def _extract_ps_functions(tmp_path: Path, script_path: Path, func_names: list[str]) -> str:
    """Extract top-level PowerShell function definitions cleanly via PS 5.1 AST."""
    extractor = tmp_path / "extract_fns.ps1"
    extractor.write_text(
        "$ErrorActionPreference = 'Stop'\n"
        "$scriptPath = $args[0]\n"
        "$names = $args[1..($args.Length - 1)]\n"
        "$errs = $null\n"
        "$ast = [System.Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref]$null, [ref]$errs)\n"
        "if ($errs) { throw ($errs -join '; ') }\n"
        "foreach ($n in $names) {\n"
        "  $fn = $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $n }, $true) | Select-Object -First 1\n"
        "  if (-not $fn) { throw \"Function $n not found in $scriptPath\" }\n"
        "  Write-Output $fn.Extent.Text\n"
        "}\n",
        encoding="utf-8",
    )
    res = subprocess.run(
        ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(extractor), str(script_path), *func_names],
        capture_output=True, text=True, check=True,
    )
    return res.stdout


@pytest.mark.skipif(sys.platform != "win32", reason="Windows PowerShell 5.1 only")
def test_powershell_scripts_parse_and_helpers_work_in_ps51(tmp_path):
    repo_root = Path(__file__).resolve().parents[2]
    ps_files = [
        repo_root / "scripts" / "install.ps1",
        repo_root / "scripts" / "uninstall.ps1",
        repo_root / "scripts" / "check-after-reboot.ps1",
        repo_root / "scripts" / "tests" / "install-smoke.ps1",
    ]

    # 1. AST parse check for all .ps1 files under Windows PowerShell 5.1.
    parse_script = tmp_path / "parse_check.ps1"
    parse_script.write_text(
        "$ErrorActionPreference = 'Stop'\n"
        "foreach ($f in $args) {\n"
        "  $errors = $null\n"
        "  $null = [System.Management.Automation.Language.Parser]::ParseFile($f, [ref]$null, [ref]$errors)\n"
        "  if ($errors) { throw \"Parse error in ${f}: $errors\" }\n"
        "}\n"
        "Write-Output 'AST_OK'\n",
        encoding="utf-8",
    )
    res = subprocess.run(
        ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(parse_script), *[str(p) for p in ps_files]],
        capture_output=True, text=True, check=True,
    )
    assert "AST_OK" in res.stdout

    # 2. Exercise extracted functions in isolation (tmp_path only, no tasks/registry/user profile writes).
    install_ps1 = repo_root / "scripts" / "install.ps1"
    uninstall_ps1 = repo_root / "scripts" / "uninstall.ps1"
    funcs = "\n\n".join([
        _extract_ps_functions(tmp_path, install_ps1, [
            "Write-JsonAtomic",
            "Test-PythonCandidate",
            "Read-SnapshotLastPass",
            "Configure-OptionalStatusLine",
            "Fetch-ReleaseAssets",
        ]),
        _extract_ps_functions(tmp_path, uninstall_ps1, ["Test-ExactOwnedDirectory"]),
    ])

    # Snapshot with empty-string key in by_model (rejected by PS 5.1 ConvertFrom-Json).
    snap_empty_key = tmp_path / "agents.json"
    write_json(snap_empty_key, {
        "schema": 1,
        "totals": {"today": {"by_project": [{"project": "p", "total": 10, "by_model": {"": 10}}]}},
        "heartbeats": {"local": {"last_pass": "2026-12-08T12:00:00+00:00"}},
    })
    snap_corrupt = tmp_path / "corrupt.json"
    snap_corrupt.write_text("{broken json", encoding="utf-8")

    # Local directories for Test-ExactOwnedDirectory.
    expected_root = tmp_path / "Programs" / "HQLivePublic"
    sibling_root = tmp_path / "Programs" / "OtherApp"
    expected_root.mkdir(parents=True)
    sibling_root.mkdir(parents=True)

    # Local release dir with ZIP but missing .sha256 -> must throw (not report Available=$false).
    bad_rel = tmp_path / "bad-rel"
    bad_rel.mkdir()
    (bad_rel / "HQLivePublic-win-x64.zip").write_bytes(b"PK\x05\x06" + b"\x00" * 18)
    empty_rel = tmp_path / "empty-rel"
    empty_rel.mkdir()

    claude_cfg = tmp_path / "claude-cfg"
    harness = tmp_path / "harness.ps1"
    harness.write_text(
        "$ErrorActionPreference = 'Stop'\n"
        + funcs
        + "\n"
        + "$pyExe = Test-PythonCandidate -Command $args[0]\n"
        + "if (-not $pyExe) { throw 'Test-PythonCandidate failed for sys.executable' }\n"
        + "$lp = Read-SnapshotLastPass -SnapshotPath $args[1] -PythonExe $pyExe\n"
        + "if ($lp -ne '2026-12-08T12:00:00+00:00') { throw \"Unexpected last_pass: $lp\" }\n"
        + "$lpBad = Read-SnapshotLastPass -SnapshotPath $args[2] -PythonExe $pyExe\n"
        + "if ($null -ne $lpBad) { throw \"Expected null for corrupt snapshot, got: $lpBad\" }\n"
        + "if (-not (Test-ExactOwnedDirectory -Candidate $args[3] -ExpectedExact $args[3])) { throw 'Exact dir match failed' }\n"
        + "if (Test-ExactOwnedDirectory -Candidate $args[4] -ExpectedExact $args[3]) { throw 'Sibling dir falsely matched' }\n"
        + "$env:CLAUDE_CONFIG_DIR = $args[5]\n"
        + "$owned = Configure-OptionalStatusLine -VenvPython $pyExe -StatusLineScript 'C:\\s.py' -SelectedDataDir 'C:\\d1' -PreviousOwned $null\n"
        + "if ($owned -is [array]) { throw 'Configure-OptionalStatusLine returned array instead of ownership record' }\n"
        + "if ($owned.command -notlike '*C:\\d1*') { throw 'Unexpected owned command' }\n"
        + "$owned2 = Configure-OptionalStatusLine -VenvPython $pyExe -StatusLineScript 'C:\\s.py' -SelectedDataDir 'C:\\d2' -PreviousOwned $owned\n"
        + "if ($owned2 -is [array] -or $owned2.command -notlike '*C:\\d2*') { throw 'DataDir update did not update owned statusLine' }\n"
        + "$relMissing = Fetch-ReleaseAssets -Version '0.1.0' -RepoSlug '' -LocalReleaseDir $args[6] -TempRoot $args[8]\n"
        + "if ($relMissing.Available) { throw 'Empty release dir reported Available=true' }\n"
        + "$shaMissingThrew = $false\n"
        + "try { $null = Fetch-ReleaseAssets -Version '0.1.0' -RepoSlug '' -LocalReleaseDir $args[7] -TempRoot $args[8] } catch { $shaMissingThrew = $true }\n"
        + "if (-not $shaMissingThrew) { throw 'Missing .sha256 did not fail closed' }\n"
        + "Write-Output \"HELPERS_OK|$pyExe\"\n",
        encoding="utf-8",
    )
    stage_tmp = tmp_path / "stage-tmp"
    stage_tmp.mkdir()
    res2 = subprocess.run(
        [
            "powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(harness),
            sys.executable, str(snap_empty_key), str(snap_corrupt),
            str(expected_root), str(sibling_root), str(claude_cfg),
            str(empty_rel), str(bad_rel), str(stage_tmp),
        ],
        capture_output=True, text=True, check=True,
    )
    assert "HELPERS_OK|" in res2.stdout
