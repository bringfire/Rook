"""Live-Rhino tests: a script or command may replace the document it runs in.

Rook used the old document after ``RunScript`` had returned, although Rhino had
deleted it. That gave a false object count of 0 and could crash Rhino: with the
old plug-in these tests fail on the count, or the Rhino is gone.

Run:
    pytest -m requires_rhino mcp_server/tests/test_script_document_closed_live.py

The Rhino named by ROOK_RHINO_PORT and ROOK_RHINO_PROCESS_ID must run a
RookNative built from this source. The tests REPLACE its active
document. Freed memory often still looks valid, so to be sure that nothing uses
it, run them once more in a Rhino started under a debugger: Windows then
overwrites freed memory. That also makes Rhino slower than the 250 ms that Rook
waits for the prompt after a refused file, so there
test_a_file_that_rhino_refuses[command] can fail with "every answer was a correct
'uncertain'". In an ordinary Rhino all tests must pass.
Start it with ROOK_ENABLE_RUNSCRIPT_SAFETY_TEST_HOOKS=1, or one test is skipped.
"""

from __future__ import annotations

from pathlib import Path
from typing import Any

import pytest

from .conftest import _get_harness_scope_from_env, _is_error, named_test_rhino, reset_document


pytestmark = [pytest.mark.requires_rhino, pytest.mark.asyncio]

COUNTS = {"objectCount", "objectsCreated", "objectIds"}
_DOC = "import Rhino\nimport Rhino.Geometry as rg\nd = Rhino.RhinoDoc.ActiveDoc\n"


async def _route(route: str, body: dict[str, Any]) -> dict[str, Any]:
    """POST to the native route. The rhino_command tool would refuse some of these commands."""
    from rook.bridge import call_rhino

    named_test_rhino()
    port, pid = _get_harness_scope_from_env()
    return await call_rhino(route, "POST", body, port=port, process_id=pid, timeout=40)


async def _run(kind: str, command: str) -> dict[str, Any]:
    """Run a Rhino command by itself (/command) or from inside a script (/execute)."""
    if kind == "command":
        return await _route("/command", {"command": command})
    code = f"{_DOC}print('ran in', d.RuntimeSerialNumber)\nRhino.RhinoApp.RunScript({command!r}, False)"
    return await _route("/execute", {"code": code})


async def _ok(route: str, body: dict[str, Any]) -> dict[str, Any]:
    result = await _route(route, body)
    assert not _is_error(result), result
    return result["data"]


async def _active() -> dict[str, Any]:
    # Not Objects.Count, which also counts objects that an undo took back.
    count = "sum(1 for _ in d.Objects)"
    data = await _ok("/execute", {"code": f"{_DOC}print(d.RuntimeSerialNumber, {count})\nprint(d.Path or '')"})
    first, _, path = data["output"].partition("\n")
    serial, count = first.split()
    return {"serial": int(serial), "count": int(count), "path": path.strip()}


async def _start(tmp_path: Path) -> tuple[Path, Path]:
    """A blank document, a Rhino 8 file with two objects, and one that this Rhino refuses."""
    await reset_document()
    good, refused = tmp_path / "two.3dm", tmp_path / "newer.3dm"
    await _ok("/execute", {"code": f"""{_DOC}
f = Rhino.FileIO.File3dm()
f.Objects.AddPoint(rg.Point3d(1, 2, 3))
f.Objects.AddLine(rg.Line(0, 0, 0, 5, 0, 0))
assert f.Write({str(good)!r}, 8)
"""})
    running = int((await _ok("/execute", {"code": "import Rhino\nprint(Rhino.RhinoApp.ExeVersion)"}))["output"])
    # Says that the next Rhino saved it. Damaged files are no use here: Rhino shows a dialog.
    content = good.read_bytes()
    assert content[24:32] == b"      80"
    refused.write_bytes(content[:24] + b"%8d" % ((running + 1) * 10) + content[32:])
    return good, refused


def _assert_replaced(result: dict[str, Any], before: dict[str, Any], after: dict[str, Any]) -> None:
    data = result["data"]
    assert after["serial"] != before["serial"]
    assert data["documentClosed"] is True, data
    assert data["closedDocumentSerialNumber"] == before["serial"]
    assert data["activeDocument"]["documentSerialNumber"] == after["serial"]
    assert data["activeDocument"]["path"].lower() == after["path"].lower()
    assert "could not be compared" in data["documentNote"]
    assert not COUNTS & set(data), data


async def _assert_uncertain_and_recover(result: dict[str, Any]) -> None:
    """Rook says that it does not know, refuses the next command, and works again after a cancel."""
    data = result["data"]
    assert result["success"] is False
    assert data["code"] == "native_command_prompt_unknown", data
    assert data["executed"] is None and data["verified"] is False and data["state_uncertain"] is True
    before = await _active()
    refused = await _route("/command", {"command": "_-Point 1,1,0"})
    assert _is_error(refused), refused
    assert refused["data"]["code"] == "native_command_state_uncertain"
    assert await _active() == before
    assert (await _ok("/command/cancel", {}))["verified"] is True


async def _replace(kind: str, command: str) -> tuple[dict[str, Any], dict[str, Any], dict[str, Any]]:
    """Replace the document until Rook reports success, and check every answer on the way.

    Drawing the new document can keep Rhino too busy to answer the prompt check.
    /command then rightly says that the end is uncertain, but not every time.
    """
    for _ in range(4):
        before = await _active()
        result = await _run(kind, command)
        after = await _active()
        _assert_replaced(result, before, after)
        if result["success"] is True:
            assert kind == "execute" or result["data"]["executed"] is True
            return result, before, after
        assert kind == "command", result
        await _assert_uncertain_and_recover(result)
    pytest.fail(f"{command}: every answer was a correct 'uncertain'. Did this Rhino start under a debugger?")


@pytest.mark.parametrize("kind", ["execute", "command"])
async def test_opening_a_file(kind: str, tmp_path: Path) -> None:
    good, _ = await _start(tmp_path)
    result, before, after = await _replace(kind, f'_-Open "{good}"')
    assert after["count"] == 2 and after["path"].lower() == str(good).lower()
    if kind == "execute":
        assert f"ran in {before['serial']}" in result["data"]["output"]


@pytest.mark.parametrize("kind", ["execute", "command"])
async def test_a_file_that_rhino_refuses(kind: str, tmp_path: Path) -> None:
    """Rhino closes the old document even when it cannot read the file."""
    _, refused = await _start(tmp_path)
    if kind == "execute":
        before = await _active()
        result = await _route("/execute", {"code": f"{_DOC}print(Rhino.RhinoDoc.Open({str(refused)!r}))"})
        after = await _active()
        assert result["success"] is True, result
        assert "None" in result["data"]["output"]
        _assert_replaced(result, before, after)
    else:
        _, _, after = await _replace(kind, f'_-Open "{refused}"')
    assert after["count"] == 0 and after["path"] == ""


@pytest.mark.parametrize("kind", ["execute", "command"])
async def test_a_new_document(kind: str, tmp_path: Path) -> None:
    await _start(tmp_path)
    # Whether Rhino crashed on the old document depended on what had reused its memory.
    for _ in range(4):
        await _replace(kind, "_-New _None")


async def test_an_uncertain_end_still_reports_the_closed_document(tmp_path: Path) -> None:
    await _start(tmp_path)
    before = await _active()
    hook = await _route("/command/_test/runscript-safety-hook", {"hook": "prompt_unknown", "enabled": True})
    if _is_error(hook):
        assert hook["data"]["error"] == "runscript_safety_test_hooks_disabled", hook
        pytest.skip("Rhino runs without ROOK_ENABLE_RUNSCRIPT_SAFETY_TEST_HOOKS=1")
    result = await _run("command", "_-New _None")
    _assert_replaced(result, before, await _active())
    await _assert_uncertain_and_recover(result)
    assert (await _ok("/command", {"command": "_-Point 1,1,0"}))["objectsCreated"] == 1


async def test_a_script_that_fails_after_it_replaced_the_document(tmp_path: Path) -> None:
    good, _ = await _start(tmp_path)
    before = await _active()
    code = f"{_DOC}print('first')\nRhino.RhinoDoc.Open({str(good)!r})\nraise ValueError('mine')"
    result = await _route("/execute", {"code": code})
    assert result["success"] is False
    assert result["data"]["output"].startswith("first")
    assert result["data"]["error"] == "ValueError: mine"
    assert "ValueError: mine" in result["data"]["traceback"]
    _assert_replaced(result, before, await _active())


async def test_the_answer_is_unchanged_when_the_document_stays(tmp_path: Path) -> None:
    await _start(tmp_path)
    before = await _active()
    ran = await _ok("/execute", {"code": _DOC + "print(d.Objects.AddPoint(rg.Point3d(0, 0, 0)))"})
    assert set(ran) == COUNTS | {"output", "stderr"}
    assert ran["objectCount"] == ran["objectsCreated"] == 1
    assert ran["objectIds"] == [ran["output"].strip()]

    command = await _ok("/command", {"command": "_-Point 1,1,0"})
    assert set(command) == {"command", "executed", "objectsCreated", "objectIds"}
    assert command["objectsCreated"] == len(command["objectIds"]) == 1
    assert (await _active())["serial"] == before["serial"]


async def test_one_undo_takes_back_the_whole_script(tmp_path: Path) -> None:
    await _start(tmp_path)
    await _ok("/execute", {"code": _DOC + "d.Objects.AddPoint(rg.Point3d(0, 5, 0))"})  # a step of its own
    added = await _ok(
        "/execute", {"code": _DOC + "for x in range(3): d.Objects.AddPoint(rg.Point3d(x, 0, 0))"}
    )
    assert added["objectsCreated"] == 3 and added["objectCount"] == 4
    await _ok("/undo", {})  # at once: another script would be the last step
    assert (await _active())["count"] == 1
