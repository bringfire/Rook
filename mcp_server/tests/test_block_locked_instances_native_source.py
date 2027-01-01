"""Source-level guards for block routes that delete an object and put another in its place.

``CRhinoDoc::DeleteObject`` refuses an object that is locked, hidden, on a
locked layer or in a reference file. A route that does not look at the result
leaves the old object next to the new one. The native plug-in only runs inside
Rhino; the behavioural counterpart is in ``test_block_locked_instances_live.py``.
"""

from __future__ import annotations

import pytest

from .test_layer_object_tools_native_source import (
    NATIVE,
    _extract_function,
    _public_tools,
    _read,
)


def _body(signature: str) -> str:
    source = _read(NATIVE / "Handlers" / "BlocksHandler.cpp")
    return " ".join(_extract_function(source, signature).split())


def _in_order(body: str, *parts: str) -> None:
    at = -1
    for part in parts:
        found = body.find(part, at + 1)
        assert found > at, f"{part!r} is missing or out of order"
        at = found


REFUSING = {
    "void HandleBlockTransformInstance(": "CreateInstanceObject(",
    "void HandleBlockReplaceInstance(": "CreateInstanceObject(",
    # The pieces are made after the instance is gone, or a refusal leaves them behind.
    "void HandleBlockExplode(": "for (int i = 0; i < pDef->ObjectCount(); ++i)",
}


@pytest.mark.parametrize("signature", REFUSING)
def test_an_instance_rhino_will_not_delete_is_refused_before_anything_is_made(signature: str) -> None:
    body = _body(signature)
    _in_order(
        body,
        "DeleteInstance(pDoc, ",
        "if (refusal) throw std::invalid_argument(refusal.message);",
        REFUSING[signature],
    )
    assert "DeleteObject(" not in body


def test_a_batch_reports_the_item_and_goes_on() -> None:
    body = _body("void HandleBlockReplaceInstanceBatch(")
    _in_order(
        body,
        "DeleteInstance(pDoc, pInstObj)",
        "if (refusal) {",
        '{"error", refusal.reason}, {"message", refusal.message}',
        "++skipped; continue;",
        "CreateInstanceObject(",
    )
    assert "DeleteObject(" not in body


def test_the_reasons_are_the_words_of_rhino_delete() -> None:
    body = _body("static DeleteRefusal DeleteInstance(")
    # Rhino decides. A layer that is only turned off does not stop it.
    _in_order(body, "if (pDoc->DeleteObject(CRhinoObjRef(obj), /*bQuiet*/ true)) return {};", "IsReference()")
    for reason in ("locked", "hidden", "not_deletable"):
        assert f'"{reason}"' in body, reason
    assert "IsVisible()" not in body


def test_a_merge_replaces_locked_and_hidden_instances_and_checks_each() -> None:
    body = _body("void HandleBlockMerge(")
    _in_order(
        body,
        # Found before the dry run answers, so that it cannot promise what execute refuses.
        "->IsReference()",
        '"reference_instances"',
        "if (dryRun)",
        "UndoScope undo(",
        "if (!pDoc->DeleteObject(",
        "/*bQuiet*/ true, /*bIgnoreModes*/ true)",
        "return wr;",
        "CreateInstanceObject(",
    )


@pytest.mark.parametrize("signature", [
    "void HandleBlockCreate(", "void HandleBlockAddObjects(", "void HandleBlockReplaceGeometry(",
])
def test_temporary_copies_go_whatever_layer_they_are_on(signature: str) -> None:
    # A copy takes over the layer, the lock and the hidden state of its source.
    body = _body(signature)
    assert body.count("DeleteTemporaryCopies(pDoc, tempIds);") == 3
    assert "for (const ON_UUID& tid : tempIds)" not in body
    helper = _body("static void DeleteTemporaryCopies(")
    assert "/*bQuiet*/ true, /*bIgnoreModes*/ true" in helper


@pytest.mark.parametrize("signature,option,change", [
    ("void HandleBlockCreate(", "replaceWithInstance", "AddInstanceDefinition("),
    ("void HandleBlockAddObjects(", "deleteOriginals", "ModifyInstanceDefinitionGeometry("),
    ("void HandleBlockReplaceGeometry(", "deleteOriginals", "ModifyInstanceDefinitionGeometry("),
])
def test_originals_that_would_stay_are_refused_before_anything_is_made(signature: str, option: str, change: str) -> None:
    body = _body(signature)
    _in_order(
        body,
        f'if ({option}) RequireDeletableOriginals(pDoc, resolvedSources, "{option}");',
        "MaterializeTransformedSource(",
        change,
        # The answer is what Rhino did and not what the caller asked for.
        'wr.data["originalsDeleted"] = ',
    )
    assert "DeleteOriginals(pDoc, objectIds)" in body
    assert f'wr.data["originalsDeleted"] = {option};' not in body


@pytest.mark.asyncio
async def test_the_descriptions_say_what_happens_to_locked_and_hidden_objects(monkeypatch) -> None:
    tools = await _public_tools(monkeypatch)
    for name in ("rhino_block_transform_instance", "rhino_block_replace_instance", "rhino_block_explode"):
        assert "locked, hidden or on a locked layer is refused" in tools[name].description, name
    batch = tools["rhino_block_replace_instance_batch"].description
    assert all(reason in batch for reason in ("locked", "hidden", "not_deletable"))
    assert "Locked and hidden instances are replaced too" in tools["rhino_block_merge"].description
    assert "reference_instances" in tools["rhino_block_merge"].description
    for name, option in (
        ("rhino_block_create", "replaceWithInstance"),
        ("rhino_block_add_objects", "deleteOriginals"),
        ("rhino_block_replace_geometry", "deleteOriginals"),
    ):
        text = tools[name].inputSchema["properties"][option]["description"]
        assert "locked, hidden, on a locked layer or in a reference file" in text, name
        assert "refused and nothing changes" in text and "false" in text, name
