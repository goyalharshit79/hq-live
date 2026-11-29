import pytest

from hqlive import rules_summary


def test_parse_strips_fence_and_empty_categories():
    text = 'ok\n```json\n{"categories":[{"title":"A","icon":"model","rules":[{"label":" x ","value":"1"},{"label":"","value":"2"}]},{"title":"B","rules":[]}]}\n```'
    assert rules_summary._parse(text) == [{"title": "A", "icon": "model", "rules": [{"label": "x", "value": "1", "detail": ""}]}]


def test_parse_rejects_empty():
    with pytest.raises(ValueError):
        rules_summary._parse('{"categories":[]}')
