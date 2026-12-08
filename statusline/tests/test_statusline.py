import io
import json
import sys
from datetime import datetime
from pathlib import Path

import pytest

from statusline import statusline


def invoke(monkeypatch, path, payload, argv=None):
    monkeypatch.setattr(sys, "stdin", io.StringIO(payload))
    statusline.main(path, argv=argv)


def test_rate_limits_uses_both_reset_formats(tmp_path, monkeypatch, capsys):
    path = tmp_path / "limits.json"
    invoke(monkeypatch, path, json.dumps({
        "model": {"display_name": "Sonnet"},
        "rate_limits": {
            "five_hour": {"used_percentage": 41, "resets_at": 1760000400},
            "seven_day": {"used_percentage": 12, "resets_at": "2025-10-09T10:20:00+00:00"},
        },
    }))
    saved = json.loads(path.read_bytes())
    assert capsys.readouterr().out == "Sonnet \u00b7 5h 41% \u00b7 wk 12%\n"
    assert datetime.fromisoformat(saved["five_hour"]["resets_at"]).timestamp() == 1760000400
    assert datetime.fromisoformat(saved["seven_day"]["resets_at"]).timestamp() == 1760005200
    for name, _ in statusline.WINDOWS:
        assert saved[name]["captured_at"] == saved["captured_at"]


def test_missing_window_retains_legacy_timestamp(tmp_path, monkeypatch, capsys):
    path = tmp_path / "limits.json"
    old = "2025-10-09T10:20:00+00:00"
    path.write_text(json.dumps({
        "captured_at": old, "seven_day": {"used_percentage": 12, "resets_at": old},
    }))
    invoke(monkeypatch, path, json.dumps({
        "model": {"display_name": "Sonnet"},
        "rate_limits": {"five_hour": {"used_percentage": 41, "resets_at": 1760000400}},
    }))
    saved = json.loads(path.read_bytes())
    assert saved["five_hour"]["captured_at"] != old
    assert saved["seven_day"] == {"captured_at": old, "used_percentage": 12, "resets_at": old}
    assert capsys.readouterr().out == "Sonnet \u00b7 5h 41% \u00b7 wk 12%\n"
    invoke(monkeypatch, path, '{"model":{"display_name":"Sonnet"}}')
    assert json.loads(path.read_bytes()) == saved
    assert capsys.readouterr().out == "Sonnet \u00b7 5h 41% \u00b7 wk 12%\n"


@pytest.mark.parametrize("payload,expected", [
    ('{"model":{"display_name":"Sonnet"}}', "Sonnet\n"),
    ('{"model":{"display_name":"Sonnet"},"rate_limits":{"five_hour":7}}', "Sonnet\n"),
    ('{', "\n"),
])
def test_absent_and_invalid_stdin(tmp_path, monkeypatch, capsys, payload, expected):
    path = tmp_path / "limits.json"
    invoke(monkeypatch, path, payload)
    assert capsys.readouterr().out == expected
    assert not path.exists()


def test_write_error_prints_model_and_leaves_file(tmp_path, monkeypatch, capsys):
    path = tmp_path / "limits.json"
    path.write_text("{}")

    def busy(*_):
        raise PermissionError

    monkeypatch.setattr(statusline.os, "replace", busy)
    invoke(monkeypatch, path, '{"model":{"display_name":"Sonnet"},"rate_limits":{"five_hour":{"used_percentage":41}}}')
    assert capsys.readouterr().out == "Sonnet\n"
    assert path.read_text() == "{}"
    assert not list(tmp_path.glob("limits-*.tmp"))


def test_custom_data_dir_with_spaces_never_writes_into_checkout(tmp_path, monkeypatch, capsys):
    checkout_limits = Path(statusline.__file__).resolve().parents[1] / "limits.json"
    existed_before = checkout_limits.exists()
    data_dir = tmp_path / "HQ Live Smoke" / "data folder"
    payload = json.dumps({
        "model": {"display_name": "Opus"},
        "rate_limits": {"five_hour": {"used_percentage": 27}},
    })

    invoke(monkeypatch, None, payload, argv=["--data", str(data_dir)])
    assert capsys.readouterr().out == "Opus \u00b7 5h 27%\n"
    target = data_dir / "limits.json"
    assert target.is_file()
    saved = json.loads(target.read_bytes())
    assert saved["five_hour"]["used_percentage"] == 27
    assert checkout_limits.exists() == existed_before

    # Explicit --output with spaces also works.
    custom_out = tmp_path / "custom output dir" / "my limits.json"
    invoke(monkeypatch, None, payload, argv=["--output", str(custom_out)])
    assert capsys.readouterr().out == "Opus \u00b7 5h 27%\n"
    assert custom_out.is_file()
    assert checkout_limits.exists() == existed_before
