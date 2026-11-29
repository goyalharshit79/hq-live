from hqlive.codex_quota import _sample


def test_account_quota_prefers_codex_bucket_and_preserves_reported_window():
    result = _sample({
        "rateLimits": {"limitId": "other", "primary": {"usedPercent": 93}},
        "rateLimitsByLimitId": {"codex": {
            "primary": {"usedPercent": 22, "windowDurationMins": 60, "resetsAt": 1795688887},
            "secondary": {"usedPercent": -1},
        }},
    })
    assert result["source"] == "account"
    assert result["primary"]["used_pct"] == 22
    assert result["primary"]["window_minutes"] == 60
    assert result["primary"]["captured_at"] == result["as_of"]
    assert "secondary" not in result
