"""The operational suite must stop when it does not get a blank document.

Everything after a reset creates, changes and deletes objects. On a refused
reset that would happen in the document the user has open.
"""

from __future__ import annotations

import importlib.util
from pathlib import Path

import pytest

SCRIPT = Path(__file__).resolve().parents[2] / "scripts" / "validate_rhino_operational_suite.py"


@pytest.mark.asyncio
async def test_suite_stops_when_the_first_reset_is_refused(monkeypatch, capsys):
    # Without this, loading the script looks for a running Rhino.
    monkeypatch.setenv("NATIVE_PORT", "1")
    spec = importlib.util.spec_from_file_location("rook_operational_suite", SCRIPT)
    suite = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(suite)
    calls = []

    async def fake_tool(name, arguments=None):
        calls.append(name)
        if name == "rhino_ping":
            return "pong"
        assert name == "rhino_document_ops", f"{name} ran after the refused reset"
        return {"success": False, "data": {"errorCode": "unsaved_changes"}}

    monkeypatch.setattr(suite, "tool", fake_tool)

    assert await suite.main() == 1
    assert calls == ["rhino_ping", "rhino_document_ops"]
    assert "FAIL: rhino_document_ops new" in capsys.readouterr().out


def test_every_reset_in_the_suite_is_checked_before_going_on():
    source = SCRIPT.read_text(encoding="utf-8")

    after_resets = source.split('tool("rhino_document_ops", {"action": "new"})')[1:]
    assert len(after_resets) == 2
    for after in after_resets:
        assert "if suite.last_failed():" in after[: after.index("await tool(")]
