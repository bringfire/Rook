"""Source-level guards for ``rhino_boolean`` and ``rhino_document_ops``.

Four faults seen with Rook 1.9.1 in Rhino 8 and 9:

- ``rhino_boolean`` ignored the documented ``deleteInputs``, and
  ``keepOriginals: true`` deleted the inputs while reporting it had not.
- document ``new`` reported success when Rhino stayed on a modified document.
- document ``open`` failed on forward slashes and blamed a corrupted file.
- document ``save`` into a missing folder raised a dialog that blocks Rhino.

The native plug-in only runs inside Rhino, so these tests pin the code that
prevents this. The behavioural counterparts are in
``test_boolean_document_ops_live.py``.
"""

from __future__ import annotations

import re

import pytest

from .test_layer_object_tools_native_source import NATIVE, _extract_function, _public_tools, _read

BOOLEAN = NATIVE / "Handlers" / "BooleanHandler.cpp"
DOCUMENT_OPS = NATIVE / "Handlers" / "DocumentOpsHandler.cpp"


def _code(source: str) -> str:
    """The source without // comments."""
    return re.sub(r"//[^\n]*", "", source)


def _boolean() -> str:
    return _code(_extract_function(_read(BOOLEAN), "void HandleBoolean"))


def _document_op(name: str) -> str:
    return _code(_extract_function(_read(DOCUMENT_OPS), f"void HandleDocument{name}("))


# --- rhino_boolean ------------------------------------------------------------


def test_boolean_reads_the_documented_field_and_the_older_one() -> None:
    handler = _boolean()

    assert '"deleteInputs"' in handler
    assert '"keepOriginals"' in handler


def test_boolean_sets_delete_input_on_every_command() -> None:
    """Rhino remembers DeleteInput between runs, so its default cannot be relied on."""
    handler = _boolean()
    commands = re.findall(r'L"(_-Boolean\w+[^"]*)"', handler)

    assert sorted(command.split()[0] for command in commands) == [
        "_-BooleanDifference",
        "_-BooleanIntersection",
        "_-BooleanSplit",
        "_-BooleanUnion",
    ]
    for command in commands:
        assert "_DeleteInput=_Yes" in command, command
    difference = next(c for c in commands if c.startswith("_-BooleanDifference"))
    assert "_DeleteCutters=_Yes" in difference


def test_boolean_keeps_inputs_by_working_on_copies() -> None:
    handler = _boolean()

    copy = handler.index("TransformObject(")
    run = handler.index("RunScript(")
    assert "ON_Xform::IdentityTransformation" in handler[copy:run]
    # Copies the command leaves behind are removed again.
    assert "DeleteObject(" in handler
    assert "deleteCopies();" in handler[run:]


def test_boolean_reports_deletion_from_the_document_not_from_the_request() -> None:
    handler = _boolean()

    assert "if (!keepOriginals)" not in handler[handler.index("RunScript(") :]


def test_boolean_accepts_target_and_tools() -> None:
    handler = _boolean()

    assert '"targetId"' in handler
    assert '"toolIds"' in handler


# --- rhino_document_ops -------------------------------------------------------


def test_new_refuses_unsaved_work_before_running_the_command() -> None:
    handler = _document_op("New")

    assert handler.index("IsModified()") < handler.index("RunScript(")
    assert '"unsaved_changes"' in handler
    assert "SetModifiedFlag" not in handler


def test_new_checks_that_the_active_document_changed() -> None:
    handler = _document_op("New")
    after = handler[handler.index("RunScript(") :]

    assert "RuntimeSerialNumber() == oldSn" in after
    assert '"new_document_failed"' in after


def test_open_gives_rhino_backslashes() -> None:
    handler = _document_op("Open")

    assert "lexically_normal()" in handler[: handler.index("RunScript(")]


def test_open_does_not_blame_the_file_when_the_cause_is_unknown() -> None:
    handler = _document_op("Open")

    assert "corrupt" not in handler
    assert '"open_failed"' in handler


def test_failed_open_leaves_unsaved_work_marked_as_unsaved() -> None:
    handler = _document_op("Open")

    assert "SetModifiedFlag(false)" in handler
    assert "SetModifiedFlag(true)" in handler[handler.index("RunScript(") :]


@pytest.mark.parametrize("name", ["Save", "SaveCopy"])
def test_saves_check_the_folder_and_cannot_raise_a_dialog(name: str) -> None:
    handler = _document_op(name)
    write = handler.index("WriteFile(")

    assert "MissingFolderError(" in handler[:write]
    assert "SetUseBatchMode(true)" in handler[:write]
    assert "WriteFailure(" in handler[write:]
    assert '"save_failed"' in _extract_function(_read(DOCUMENT_OPS), "WriteResult WriteFailure(")


# --- The Python tools ---------------------------------------------------------


@pytest.mark.asyncio
async def test_boolean_schema_documents_delete_inputs(monkeypatch) -> None:
    tool = (await _public_tools(monkeypatch))["rhino_boolean"]

    assert tool.inputSchema["properties"]["deleteInputs"]["type"] == "boolean"


@pytest.mark.asyncio
async def test_boolean_tool_sends_delete_inputs_and_target_first(monkeypatch) -> None:
    from rook import server

    calls = []

    async def fake_call_rhino(endpoint, method="GET", data=None, **_kwargs):
        calls.append((endpoint, method, data))
        return {"success": True, "data": {}}

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)
    await server._call_tool_dispatch(
        "rhino_boolean",
        {"operation": "difference", "targetId": "a", "toolIds": ["b", "c"], "deleteInputs": False},
    )

    assert calls[-1] == (
        "/boolean",
        "POST",
        {"operation": "difference", "ids": ["a", "b", "c"], "deleteInputs": False},
    )
