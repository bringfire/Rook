"""``test_viewport_capture_live.py`` deletes all objects, so it may only reach a Rhino
that was started for testing.

These tests run that file with everything that talks to Rhino replaced by a
recorder. They run without Rhino.
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
from pathlib import Path

import pytest

_REPO_ROOT = Path(__file__).resolve().parents[2]
_LIVE = Path(__file__).with_name("test_viewport_capture_live.py")

# Loaded into the inner run with -p. Every way to Rhino writes a line and then fails.
_RECORDER = '''
import os, sys, types
import httpx

def _record(what):
    with open(os.environ["RECORDED_REQUESTS"], "a", encoding="utf-8") as log:
        log.write(what + "\\n")
    raise RuntimeError("recorded, not sent: " + what)

async def _tool(name, arguments):
    _record(f"{name} {arguments.get('session')}")

server = types.ModuleType("rook.server")
server._mcp_tool_executor = _tool
sys.modules["rook.server"] = server
httpx.Client.send = lambda self, request, **kw: _record(str(request.url))

async def _send(self, request, **kw):
    _record(str(request.url))

httpx.AsyncClient.send = _send
'''


def _run_live_file(
    tmp_path: Path, environment: dict[str, str], record: dict | None = None
) -> tuple[list[str], str]:
    """The requests the live file tried to send, and the pytest output."""
    (tmp_path / "request_recorder.py").write_text(_RECORDER, encoding="utf-8")
    discovery = tmp_path / "Rook" / "discovery"
    discovery.mkdir(parents=True)
    if record is not None:
        path = discovery / f"instance-{record['processId']}-native.json"
        path.write_text(json.dumps(record), encoding="utf-8")

    log = tmp_path / "requests.txt"
    env = {k: v for k, v in os.environ.items() if not k.startswith(("ROOK_", "PYTEST_"))}
    env |= {
        "LOCALAPPDATA": str(tmp_path),
        "PYTHONPATH": os.pathsep.join([str(tmp_path), str(_REPO_ROOT / "mcp_server" / "src")]),
        "RECORDED_REQUESTS": str(log),
        **environment,
    }
    done = subprocess.run(
        [sys.executable, "-m", "pytest", str(_LIVE), "-m", "requires_rhino", "-q", "-rsfE",
         "-p", "request_recorder", "-p", "no:cacheprovider"],
        cwd=_REPO_ROOT, env=env, capture_output=True, text=True, encoding="utf-8",
        errors="replace", timeout=300,
    )
    output = done.stdout + done.stderr
    requests = log.read_text(encoding="utf-8").splitlines() if log.exists() else []
    assert " passed" not in output, output
    return requests, output


_PID, _PORT = 4711, 50123
_RECORD = {"processId": _PID, "port": _PORT, "pluginType": "native", "host": "127.0.0.1"}
_BOTH = {"ROOK_RHINO_PORT": str(_PORT), "ROOK_RHINO_PROCESS_ID": str(_PID)}


@pytest.mark.parametrize(
    ("environment", "record", "reason"),
    [
        # An ordinary Rhino is open and nothing says that it is for testing.
        ({}, _RECORD, "ROOK_RHINO_PORT"),
        ({"ROOK_RHINO_PORT": str(_PORT)}, _RECORD, "ROOK_RHINO_PROCESS_ID"),
        ({"ROOK_RHINO_PROCESS_ID": str(_PID)}, _RECORD, "ROOK_RHINO_PORT"),
        (_BOTH, None, "discovery"),
        (_BOTH, {**_RECORD, "port": _PORT + 1}, "same owned runtime"),
    ],
    ids=["no-variables", "no-pid", "no-port", "no-such-rhino", "port-of-another-rhino"],
)
def test_no_request_without_an_owned_rhino(
    environment: dict[str, str], record: dict | None, reason: str, tmp_path: Path
) -> None:
    requests, output = _run_live_file(tmp_path, environment, record)
    assert requests == [], output
    assert reason in output


def test_the_recorder_sees_the_requests_to_an_owned_rhino(tmp_path: Path) -> None:
    """Without this, an inner run that never starts would pass the test above."""
    requests, output = _run_live_file(tmp_path, _BOTH, _RECORD)
    assert requests, output
    assert all(line.endswith(f" rhino-{_PID}") for line in requests), requests
