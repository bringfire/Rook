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
    # Rhino does not say what happens to them when it refuses, so they are
    # looked up by a number taken before the call, never through the pointer.
    _in_order(
        body,
        "serials.push_back(member->RuntimeSerialNumber());",
        "ModifyInstanceDefinitionGeometry(",
        "CRhinoObject::FromRuntimeSerialNumber(",
        ".release();",
        "if (!ok) throw",
    )
    assert "member->Document()" not in body
    # The SDK header: with TRUE, message boxes pop up.
    assert "/*bQuiet*/ false" in body and "/*bQuiet*/ true" not in body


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
        # Nothing else may write into the record, or be undone with it.
        "DispatchDrainSuspension",
        "const RebaseState before = ReadRebaseState(",
        "UndoTransaction transaction(",
        "try {",
        "CommitDefinition(pDoc, rebase.leaf);",
        "UpdateDefinitionBasePoint(",
        "MoveInstance(",
        "CommitDefinition(pDoc, parent);",
        "RequireReferences(pDoc, parent,",
        "ReadDefinitionBounds(",
        "transaction.Commit();",
        "catch (const std::exception& ex)",
        "transaction.RollBack() && ReadRebaseState(",
        "== before",
        "throw RebaseFailed(",
    )
    for signature in ROUTES:
        handler = _body(signature)
        assert "catch (const RebaseFailed& ex)" in handler, signature
    report = _body("static WriteResult RebaseFailure(")
    assert 'wr.data["restored"] = ex.restored;' in report


def test_restored_covers_the_attributes_too() -> None:
    state = _body("static RebaseState ReadRebaseState(")
    # Of the members and of the instances: layer, groups, name, mapping, page
    # and the rest. The comparison of attributes leaves out user strings.
    assert state.count("attributes.push_back(") == 1
    assert state.count("writeAttributes(") == 2
    assert "SerializeAttributeUserStrings(" in state
    # A member can hold the right transform and show another definition.
    assert "nested->InstanceDefinition()" in state


def test_the_references_in_the_parents_are_read_back() -> None:
    stage = _body("static StagedDefinition StageDefinition(")
    assert "staged.references.push_back(" in stage
    check = _body("static void RequireReferences(")
    for part in ("ObjectCount()", "InstanceDefinition()->Index()", "InstanceXform()"):
        assert part in check, part


def test_the_plan_hash_names_what_the_plan_changes() -> None:
    # Counts alone stay equal when one member or instance replaces another.
    body = _body("static std::string ComputeRecursivePlanHash(")
    assert "->Object(i)->Attributes().m_uuid" in body or "member->Attributes().m_uuid" in body
    assert "instance->Attributes().m_uuid" in body
    # The leaf's own members as well: a solid added inside its box moves
    # neither the anchor nor any count.
    assert "memberIds(pLeaf)" in body and "memberIds(pParent)" in body
    assert "std::sort(instanceIds.begin(), instanceIds.end());" in body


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
    # What to keep is read before the first change, which may already alter it.
    stage = _body("static StagedRebase StageRebase(")
    for state in ("entry.hasHistory =", "entry.copiedHistory =", "entry.selected ="):
        assert state in stage, state
    assert "old->IsSelected()" not in body and "old->CopyHistoryOnReplace()" not in body


def test_a_selection_that_was_not_restored_is_reported() -> None:
    body = _body("static CombinedBounds ExecuteRebase(")
    # Read when every step is done, and no reason to take the rebase back.
    _in_order(body, "transaction.Commit();", "->IsSelected(true) != instance.selected", "return after;")
    # Selected parts of a block count too; IsSelected() leaves them out.
    assert "entry.selected = inst->IsSelected(true);" in _read(BLOCKS)
    assert "rebase.selectionNotRestored.push_back(" in body
    report = _body("static void WriteSelectionNotRestored(")
    for field in ('data["selectionNotRestoredCount"]', 'data["selectionNotRestoredIds"]'):
        assert field in report, field
    for signature in ROUTES:
        _in_order(_body(signature), "ExecuteRebase(", "WriteSelectionNotRestored(staged, wr.data);")


@pytest.mark.asyncio
async def test_descriptions_state_what_a_rebase_keeps(monkeypatch) -> None:
    tools = await _public_tools(monkeypatch)
    for name in ("rhino_block_rebase", "rhino_block_rebase_recursive"):
        text = " ".join(tools[name].description.split())
        assert "locked and hidden ones included, keep their ids" in text, name
        # A definition gives its new members ids of its own.
        assert "get new ids" in text, name
        assert "restored" in text, name
        assert "selectionNotRestoredIds" in text, name
