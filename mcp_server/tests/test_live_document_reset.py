"""The live tests' document reset may only reach a Rhino that was started for testing.

With one Rhino open, Rook connects to it by itself. So a test run started
without naming a test Rhino would replace whatever document the user has open.
These tests need no Rhino: every tool call is recorded instead of sent.
"""

from __future__ import annotations

import asyncio
import json

import pytest

from . import conftest

PID, PORT = 4711, 50123
BOTH = {"ROOK_RHINO_PORT": str(PORT), "ROOK_RHINO_PROCESS_ID": str(PID)}


@pytest.fixture
def calls(monkeypatch, tmp_path):
    """The recorded calls. One Rhino is running."""
    from rook import rhino_launch, server

    recorded = []

    async def record(name, arguments):
        recorded.append((name, arguments))
        return {"success": True}

    (tmp_path / f"instance-{PID}-native.json").write_text(
        json.dumps({"processId": PID, "port": PORT, "pluginType": "native", "host": "127.0.0.1"}),
        encoding="utf-8",
    )
    monkeypatch.setattr(rhino_launch, "default_discovery_dir", lambda: tmp_path)
    monkeypatch.setattr(server, "_mcp_tool_executor", record)
    for name in BOTH:
        monkeypatch.delenv(name, raising=False)
    return recorded


def _reset() -> None:
    asyncio.run(conftest.reset_document())


def _fixture() -> None:
    next(conftest.fresh_document.__wrapped__())


@pytest.mark.parametrize("start", [_reset, _fixture])
@pytest.mark.parametrize(
    ("environment", "outcome"),
    [
        ({}, pytest.skip.Exception),
        ({"ROOK_RHINO_PORT": str(PORT)}, RuntimeError),
        ({"ROOK_RHINO_PROCESS_ID": str(PID)}, RuntimeError),
        ({**BOTH, "ROOK_RHINO_PROCESS_ID": str(PID + 1)}, RuntimeError),
        ({**BOTH, "ROOK_RHINO_PORT": str(PORT + 1)}, RuntimeError),
    ],
    ids=["no-variables", "no-pid", "no-port", "no-such-rhino", "port-of-another-rhino"],
)
def test_nothing_is_sent_without_a_named_test_rhino(calls, monkeypatch, start, environment, outcome):
    for name, value in environment.items():
        monkeypatch.setenv(name, value)

    with pytest.raises(outcome):
        start()

    assert calls == []


@pytest.mark.parametrize("start", [_reset, _fixture])
def test_every_call_goes_to_the_named_test_rhino(calls, monkeypatch, start):
    for name, value in BOTH.items():
        monkeypatch.setenv(name, value)

    start()

    assert ("rhino_document_ops", {"action": "new", "session": f"rhino-{PID}"}) in calls
    assert {arguments["session"] for _, arguments in calls} == {f"rhino-{PID}"}


@pytest.mark.parametrize("failing", ["rhino_execute", "rhino_document_ops"])
def test_a_failed_reset_stops_the_test(calls, monkeypatch, failing):
    from rook import server

    async def fail(name, arguments):
        calls.append((name, arguments))
        return {"success": name != failing}

    for name, value in BOTH.items():
        monkeypatch.setenv(name, value)
    monkeypatch.setattr(server, "_mcp_tool_executor", fail)

    with pytest.raises(RuntimeError, match=failing):
        _reset()

    assert calls[-1][0] == failing
