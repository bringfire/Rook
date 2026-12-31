"""Source-level guards for ``rhino_boolean`` and ``rhino_document_ops``.

Faults seen with Rook 1.9.1 in Rhino 8 and 9:

- ``rhino_boolean`` ignored the documented ``deleteInputs``, and
  ``keepOriginals: true`` deleted the inputs while reporting it had not.
- document ``new`` reported success when Rhino stayed on a modified document.
- document ``open`` failed on forward slashes and blamed a corrupted file.
- document ``save`` into a missing folder raised a dialog that blocks Rhino.

A review then found that document ``open`` silently discarded unsaved changes,
and that a boolean changed Rhino's remembered DeleteInput setting.

Later: opening a file that is not a ``.3dm`` raised a dialog that blocks Rhino,
and one from a newer Rhino reported success with an empty document.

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


def test_boolean_leaves_rhinos_command_settings_alone() -> None:
    """Rhino remembers a scripted DeleteInput for the user's own next boolean."""
    source = _code(_read(BOOLEAN))

    assert "RunScript(" not in source
    for operation in ("Union", "Difference", "Intersection", "Split"):
        assert f"RhinoBoolean{operation}(" in source


def test_boolean_computes_and_checks_before_it_changes_the_document() -> None:
    """Opening an undo record, even one that is undone, clears what can be redone."""
    handler = _boolean()

    compute, check, commit = (
        handler.index(step) for step in ("ComputeBoolean(", "IsNormal()", "CommitBoolean(")
    )
    assert compute < check < commit
    assert "UndoScope" not in handler
    assert "UndoScope" in _extract_function(_read(BOOLEAN), "std::vector<ON_UUID> CommitBoolean(")


def test_boolean_does_not_touch_the_selection() -> None:
    source = _code(_read(BOOLEAN))

    assert "Select(" not in source


def test_boolean_reports_deletion_from_the_document_not_from_the_request() -> None:
    handler = _boolean()

    assert "keepOriginals" not in handler[handler.index("CommitBoolean(") :]
    assert '"remainingInputIds"' in handler


def test_boolean_accepts_target_and_tools() -> None:
    handler = _boolean()

    assert '"targetId"' in handler
    assert '"toolIds"' in handler


# --- rhino_document_ops -------------------------------------------------------


def test_new_refuses_unsaved_work_before_running_the_command() -> None:
    handler = _document_op("New")

    assert handler.index("return UnsavedChanges(") < handler.index("RunScript(")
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


def test_open_refuses_unsaved_work_before_touching_it() -> None:
    handler = _document_op("Open")

    refuse = handler.index("if (wasModified && !mayDiscard)\n            return UnsavedChanges(")
    # Leave to discard names one document and is checked against the active one.
    assert "pOldDoc->GetPathName()).CompareNoCase(discardChangesIn) == 0" in handler[:refuse]
    assert refuse < handler.index("SetModifiedFlag(false)") < handler.index("RunScript(")


def test_open_checks_the_file_before_rhino_is_asked() -> None:
    handler = _document_op("Open")

    # On the main thread: the check can write to an error log that all of Rhino shares.
    check = handler.index("!RhinoCanRead(widePath, failure, partMissing)")
    assert handler.index("Dispatch(") < check < handler.index("IsModified()") < handler.index("RunScript(")

    readable = _code(_extract_function(_read(DOCUMENT_OPS), "bool RhinoCanRead("))
    for code in ("file_not_readable", "not_a_rhino_file", "newer_rhino_file", "file_damaged"):
        assert f'"{code}"' in readable
    # The live tests can make a read fail, but not a seek.
    failed = readable.index("SeekFailedDuringReading")
    assert readable.index("std::ferror(") < failed
    # Asked after the header and after the tables, before the file is called damaged.
    header, tables = [match.start() for match in re.finditer(r"if \(readingFailed\(\)\)", readable)]
    assert failed < header < readable.index('"not_a_rhino_file"')
    assert readable.index("TCODE_HISTORYRECORD_TABLE") < tables < readable.index("return true;", tables)
    # The running Rhino's own limit, not a version number of the build.
    assert "ON_BinaryArchive::CurrentArchiveVersion()" in readable


def test_open_does_not_report_success_for_the_empty_document_rhino_leaves() -> None:
    handler = _document_op("Open")
    after = handler[handler.index("RunScript(") :]

    given_up = after.index("ON_wString(pNewDoc->GetTitle()).IsEmpty()")
    assert given_up < after.index("now shows an empty, unnamed one") < after.rindex("wr.success = true;")


@pytest.mark.parametrize("name", ["New", "Open"])
def test_replacing_a_document_is_refused_when_the_caller_means_another(name: str) -> None:
    handler = _document_op(name)

    assert handler.index("if (IsNotActive(docSn, ") < handler.index("IsModified()") < handler.index("RunScript(")


def test_open_of_a_missing_file_is_a_structured_error() -> None:
    handler = _document_op("Open")

    assert 'OpFailure("file_not_found"' in handler[: handler.index("Dispatch(")]


def test_failed_open_leaves_unsaved_work_marked_as_unsaved() -> None:
    handler = _document_op("Open")
    failed = handler[handler.index("RunScript(") :]

    # Before the two cases where the old document stays: open failed, or was not needed.
    restored = failed.index("if (wasModified)\n                pNewDoc->SetModifiedFlag(true);")
    assert restored < failed.index('"alreadyOpen"') < failed.index("The previous document is still active")


def test_new_does_not_report_success_without_a_document() -> None:
    handler = _document_op("New")
    after = handler[handler.index("RunScript(") :]

    assert "if (!pNewDoc)\n        {\n            return OpFailure(" in after
    assert '"Untitled"' not in after


@pytest.mark.parametrize("name", ["Save", "SaveCopy"])
def test_saves_check_the_folder_and_cannot_raise_a_dialog(name: str) -> None:
    handler = _document_op(name)
    write = handler.index("WriteFile(")

    assert "NoFolderFor(" in handler[:write]
    assert "SetUseBatchMode(true)" in handler[:write]
    assert "WriteFile(opts, written)" in handler
    assert ", written);" in handler[handler.index("WriteFailure(") :]


def test_save_failure_passes_on_rhinos_reason() -> None:
    failure = _extract_function(_read(DOCUMENT_OPS), "WriteResult WriteFailure(")

    assert "WriteFailedReasonDescription()" in failure
    assert '"save_failed"' in failure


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
