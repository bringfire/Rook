"""Source-level guards for what a block rebase must leave where it is.

A rebase moves a definition's geometry and compensates everything that uses the
definition, so nothing may move in the model. The native plug-in only runs
inside Rhino; these tests pin the statements that keep that true. The
behavioural counterparts are in ``test_block_rebase_live.py``.
"""

from __future__ import annotations

import pytest

from .test_layer_object_tools_native_source import (
    NATIVE,
    _extract_function,
    _public_tools,
    _read,
)

BLOCKS = NATIVE / "Handlers" / "BlocksHandler.cpp"


def _body(signature: str) -> str:
    """The function's definition, past any forward declaration, on one line."""
    source = _read(BLOCKS)
    return " ".join(_extract_function(source[source.rindex(signature) :], signature).split())


ROUTES = ("void HandleBlockRebase(", "void HandleBlockRebaseRecursive(")


def _in_order(body: str, *parts: str) -> None:
    at = -1
    for part in parts:
        found = body.find(part, at + 1)
        assert found > at, part
        at = found


def test_a_nested_block_moves_in_the_right_coordinates() -> None:
    body = _body("static StagedDefinition StageDefinition(")
    # The leaf's own content moves in the leaf's coordinates, outside a nested
    # block's own transform. A reference to the rebased definition is
    # compensated inside its transform, so its linear part turns the move.
    assert "? nested->InstanceXform() * compensation : definitionDelta" in body
    # What a reference shows stays where it is, and so must its mapping.
    assert "copy->Attributes().m_rendering_attributes.m_mappings = " in body


def test_replacements_are_built_outside_the_document() -> None:
    body = _body("static StagedDefinition StageDefinition(")
    # TransformObject keeps the type, user data and mapping of a member.
    # Rebuilding it from its geometry turned extrusions into Breps.
    assert "/*bAddNewObjectToDoc*/ false, /*bDeleteOriginal*/ false" in body
    assert "DuplicateRhinoObject()" in body
    assert "AddGeometryToDoc(" not in body and "CreateInstanceObject(" not in body


def test_the_definition_takes_over_the_staged_objects() -> None:
    # ModifyInstanceDefinitionGeometry adopts objects that are in no document.
    # Freeing one afterwards is a double free, which crashed Rhino.
    body = _body("static void CommitDefinition(")
    _in_order(body, "ModifyInstanceDefinitionGeometry(", "if (member->Document()) member.release();", "if (!ok) throw")


@pytest.mark.parametrize("signature", ROUTES)
def test_everything_is_checked_and_built_before_the_first_change(signature: str) -> None:
    body = _body(signature)
    # In a dry run too, so that it cannot promise what execute then refuses.
    _in_order(body, "StageRebase(", "if (dryRun)", "ExecuteRebase(")
    assert "UndoScope" not in body
    stage = _body("static StagedRebase StageRebase(")
    _in_order(stage, "RequireRewritable(", "StageDefinition(")


def test_every_definition_a_rebase_rewrites_is_checked() -> None:
    check = _body("static void RequireRewritable(")
    for condition in (
        "IsInLinkedBlockReferenceModel()",
        "IsInWorksessionReferenceModel()",
        "IDEF_UPDATE_TYPE::Linked",
        "!member->Geometry()",
        "!nested->InstanceDefinition()",
    ):
        assert condition in check, condition
    stage = _body("static StagedRebase StageRebase(")
    assert "for (const int parentIndex : parentIndexes)" in stage
    assert "inst->IsReference()" in stage


def test_a_failed_rebase_is_undone_and_checked() -> None:
    body = _body("static CombinedBounds ExecuteRebase(")
    _in_order(
        body,
        "const std::string before = DescribeRebaseState(",
        "UndoTransaction transaction(",
        "try {",
        "CommitDefinition(pDoc, rebase.leaf);",
        "UpdateDefinitionBasePoint(",
        "MoveInstance(",
        "CommitDefinition(pDoc, parent);",
        "ReadDefinitionBounds(",
        "transaction.Commit();",
        "catch (const std::exception& ex)",
        "transaction.RollBack() && DescribeRebaseState(",
        "== before",
        "throw RebaseFailed(",
    )
    for signature in ROUTES:
        handler = _body(signature)
        assert "catch (const RebaseFailed& ex)" in handler, signature
    report = _body("static WriteResult RebaseFailure(")
    assert 'wr.data["restored"] = ex.restored;' in report


def test_a_rollback_can_only_undo_its_own_record() -> None:
    source = _read(NATIVE / "Infrastructure" / "UndoScope.h")
    source = source[source.index("class UndoTransaction") :]
    start = " ".join(_extract_function(source, "UndoTransaction(CRhinoDoc* pDoc").split())
    # No record, no change: Rhino returns 0 when undo is off or a command runs.
    _in_order(start, "BeginUndoRecordEx(", "if (m_sn == 0) throw", "AddCustomUndoEvent(")
    # Undo takes back the last record. The event keeps ours from being empty,
    # and so skipped, which would take back the user's own last step instead.
    roll = " ".join(_extract_function(source, "bool RollBack()").split())
    _in_order(roll, "EndUndoRecord(m_sn)", "SafeDocUndo(m_pDoc)", "ClearRedoRecords()", "return *m_undone;")


def test_instances_keep_their_identity_and_state() -> None:
    body = _body("static void MoveInstance(")
    # Locked and hidden instances move too: the definition has already changed.
    assert "/*bDeleteOriginal*/ true, /*bIgnoreModes*/ true" in body
    assert "SetCopyHistoryOnReplace(true)" in body
    assert "CreateInstanceObject(" not in body and "DeleteObject(" not in body
    # The model does not move, so a mapping on the instance must not either.
    assert "ModifyObjectAttributes(" in body
    for kept in ("m_uuid", "HistoryRecord()", "IsSelected()", "InstanceXform()"):
        assert kept in body, kept


@pytest.mark.asyncio
async def test_descriptions_state_what_a_rebase_keeps(monkeypatch) -> None:
    tools = await _public_tools(monkeypatch)
    for name in ("rhino_block_rebase", "rhino_block_rebase_recursive"):
        text = " ".join(tools[name].description.split())
        assert "locked and hidden ones included, keep their ids" in text, name
        # A definition gives its new members ids of its own.
        assert "get new ids" in text, name
        assert "restored" in text, name
