"""Live-Rhino tests for ``rhino_boolean`` inputs and ``rhino_document_ops``.

Covers, against a real document:
  - ``deleteInputs: false`` (and the older ``keepOriginals: true``) keeps both
    inputs and leaves no copies behind; the default deletes them, whatever
    DeleteInput value Rhino remembered from an earlier run
  - ``targetId``/``toolIds`` subtracts the tools from the target
  - ``new`` refuses a document with unsaved changes and leaves it alone
  - ``open`` accepts forward slashes, and a failed open leaves unsaved work
    marked as unsaved
  - ``save`` and ``save_copy`` into a missing folder return a structured error
    at once instead of raising a dialog

Run:
    pytest -m requires_rhino mcp_server/tests/test_boolean_document_ops_live.py

Rhino must be running with a RookNative built from this source. The tests
REPLACE the active document: run them in a throwaway session.
"""

from __future__ import annotations

import asyncio
import os
from pathlib import Path
from typing import Any

import pytest

from .conftest import _is_error, fresh_document, reset_document  # noqa: F401 — fixture import


pytestmark = [pytest.mark.requires_rhino, pytest.mark.asyncio]

# Target 10 x 10 x 10, tool 20 x 20 x 20 from (5, 5, 5): different sizes, so
# "target minus tool" and "tool minus target" have different volumes.
TARGET, TOOL, OVERLAP = 1000.0, 8000.0, 125.0


async def _tool(name: str, arguments: dict[str, Any]) -> Any:
    from rook.server import _mcp_tool_executor

    # A dialog would block Rhino until the request times out; fail long before.
    return await asyncio.wait_for(_mcp_tool_executor(name, arguments), timeout=20)


async def _script(code: str) -> str:
    result = await _tool("rhino_execute", {"code": code})
    assert not _is_error(result), result
    return result["output"].strip()


async def _boxes() -> tuple[str, str]:
    output = await _script(
        """
import Rhino
doc = Rhino.RhinoDoc.ActiveDoc
for name, a, b in (("target", 0, 10), ("tool", 5, 25)):
    attributes = Rhino.DocObjects.ObjectAttributes()
    attributes.Name = name
    box = Rhino.Geometry.BoundingBox(a, a, a, b, b, b)
    print(doc.Objects.AddBrep(Rhino.Geometry.Brep.CreateFromBox(box), attributes))
"""
    )
    target, tool = output.split()
    return target, tool


async def _volumes() -> dict[str, float]:
    output = await _script(
        """
import Rhino
for o in Rhino.RhinoDoc.ActiveDoc.Objects:
    print(o.Id, o.Geometry.GetVolume())
"""
    )
    return {line.split()[0]: float(line.split()[1]) for line in output.splitlines() if line.strip()}


async def _document() -> dict[str, Any]:
    output = await _script(
        "import Rhino\nd = Rhino.RhinoDoc.ActiveDoc\n"
        "print(d.RuntimeSerialNumber); print(d.Modified); print(d.Objects.Count); print(d.Path)"
    )
    serial, modified, count, path = output.splitlines()
    return {"serial": serial, "modified": modified == "True", "count": int(count), "path": path}


def _failure(result: Any, code: str) -> dict[str, Any]:
    assert _is_error(result), result
    data = result["data"]
    assert data["errorCode"] == code, data
    assert data["error"] and data["next_action"]
    return data


# --- rhino_boolean ------------------------------------------------------------


@pytest.mark.parametrize("keep", [{"deleteInputs": False}, {"keepOriginals": True}])
@pytest.mark.parametrize(
    ("operation", "expected"),
    [
        ("union", [TARGET + TOOL - OVERLAP]),
        ("difference", [TARGET - OVERLAP]),
        ("intersection", [OVERLAP]),
        ("split", [OVERLAP, TARGET - OVERLAP]),
    ],
)
async def test_boolean_keeps_inputs_when_asked(fresh_document, operation, expected, keep):
    target, tool = await _boxes()

    result = await _tool("rhino_boolean", {"operation": operation, "ids": [target, tool], **keep})

    assert not _is_error(result), result
    assert result["deletedOriginals"] is False
    volumes = await _volumes()
    assert volumes.pop(target) == pytest.approx(TARGET)
    assert volumes.pop(tool) == pytest.approx(TOOL)
    assert sorted(volumes) == sorted(result["resultIds"])
    assert sorted(volumes.values()) == pytest.approx(expected)


async def test_boolean_that_keeps_inputs_is_one_undo_step(fresh_document):
    target, tool = await _boxes()
    result = await _tool(
        "rhino_boolean", {"operation": "union", "ids": [target, tool], "deleteInputs": False}
    )
    assert not _is_error(result), result

    await _tool("rhino_document_ops", {"action": "undo"})

    assert sorted(await _volumes()) == sorted([target, tool])


async def test_boolean_deletes_inputs_by_default_even_if_rhino_remembers_no(fresh_document):
    target, tool = await _boxes()
    try:
        # What a user leaves behind by setting DeleteInput=No on the command line.
        await _script(
            "import Rhino\nRhino.RhinoApp.RunScript("
            f"'_-BooleanUnion _DeleteInput=_No _SelId {target} _SelId {tool} _Enter', False)\n"
            "d = Rhino.RhinoDoc.ActiveDoc\n"
            f"[d.Objects.Delete(o.Id, True) for o in list(d.Objects) if str(o.Id) not in ('{target}', '{tool}')]"
        )
        assert sorted(await _volumes()) == sorted([target, tool])

        result = await _tool("rhino_boolean", {"operation": "union", "ids": [target, tool]})

        assert result["deletedOriginals"] is True
        assert list(await _volumes()) == result["resultIds"]
    finally:
        await _script(
            "import Rhino\nRhino.RhinoApp.RunScript('_-BooleanUnion _DeleteInput=_Yes _Enter', False)"
        )


async def test_boolean_without_a_result_leaves_the_document_alone(fresh_document):
    target, tool = await _boxes()
    await _tool("rhino_transform", {"ids": [tool], "operation": "move", "vector": [100, 0, 0]})
    before = await _volumes()

    result = await _tool(
        "rhino_boolean", {"operation": "union", "ids": [target, tool], "deleteInputs": False}
    )

    assert _is_error(result), result
    assert sorted(await _volumes()) == sorted(before)


async def test_difference_takes_target_and_tools(fresh_document):
    target, tool = await _boxes()

    result = await _tool(
        "rhino_boolean",
        {"operation": "difference", "targetId": tool, "toolIds": [target], "deleteInputs": False},
    )

    assert not _is_error(result), result
    volumes = await _volumes()
    assert [volumes[i] for i in result["resultIds"]] == pytest.approx([TOOL - OVERLAP])


async def test_boolean_refuses_contradicting_fields(fresh_document):
    target, tool = await _boxes()

    result = await _tool(
        "rhino_boolean",
        {"operation": "union", "ids": [target, tool], "deleteInputs": True, "keepOriginals": True},
    )

    assert _is_error(result), result
    assert sorted(await _volumes()) == sorted([target, tool])


# --- rhino_document_ops -------------------------------------------------------


async def test_new_refuses_unsaved_changes_and_keeps_them(fresh_document):
    await _boxes()
    before = await _document()

    result = await _tool("rhino_document_ops", {"action": "new"})

    _failure(result, "unsaved_changes")
    assert await _document() == before


async def test_new_replaces_a_saved_document(fresh_document, tmp_path):
    await _boxes()
    before = await _document()
    saved = await _tool("rhino_document_ops", {"action": "save", "path": str(tmp_path / "a.3dm")})
    assert not _is_error(saved), saved

    result = await _tool("rhino_document_ops", {"action": "new"})

    assert not _is_error(result), result
    after = await _document()
    assert after["serial"] != before["serial"]
    assert after["count"] == 0


@pytest.mark.parametrize("slashes", ["forward", "back", "mixed"])
async def test_open_accepts_any_slashes(fresh_document, tmp_path, slashes):
    await _boxes()
    path = str(tmp_path / "with space.3dm")
    saved = await _tool("rhino_document_ops", {"action": "save", "path": path})
    assert not _is_error(saved), saved
    await reset_document()
    asked = {
        "back": path,
        "forward": path.replace("\\", "/"),
        "mixed": path.replace("\\", "/", 2),
    }[slashes]

    result = await _tool("rhino_document_ops", {"action": "open", "path": asked})

    assert not _is_error(result), result
    assert result["objectCount"] == 2
    assert os.path.normcase((await _document())["path"]) == os.path.normcase(path)
    await reset_document()  # release the file


@pytest.mark.parametrize("action", ["save", "save_copy"])
async def test_save_into_a_missing_folder_is_refused(fresh_document, tmp_path, action):
    await _boxes()
    before = await _document()
    path = tmp_path / "missing" / "a.3dm"

    result = await _tool("rhino_document_ops", {"action": action, "path": str(path)})

    data = _failure(result, "folder_not_found")
    assert Path(data["folder"]) == path.parent
    assert not path.parent.exists()
    assert await _document() == before


@pytest.mark.parametrize("action", ["save", "save_copy"])
async def test_save_over_a_read_only_file_is_refused(fresh_document, tmp_path, action):
    await _boxes()
    path = tmp_path / "locked.3dm"
    path.write_bytes(b"keep")
    path.chmod(0o444)
    try:
        result = await _tool("rhino_document_ops", {"action": action, "path": str(path)})

        _failure(result, "save_failed")
        assert path.read_bytes() == b"keep"
    finally:
        path.chmod(0o666)


async def test_save_still_retargets_the_document(fresh_document, tmp_path):
    await _boxes()
    path = tmp_path / "a.3dm"

    result = await _tool("rhino_document_ops", {"action": "save", "path": str(path)})

    assert not _is_error(result), result
    assert path.stat().st_size > 0
    after = await _document()
    assert os.path.normcase(after["path"]) == os.path.normcase(str(path))
    assert after["modified"] is False
    await reset_document()  # release the file
