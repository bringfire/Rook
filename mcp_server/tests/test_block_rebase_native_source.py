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


def test_a_nested_block_in_the_leaf_moves_with_the_leafs_own_geometry() -> None:
    body = _body("static bool MaterializeDefinitionObjects(")
    # The move is in the leaf's coordinates, outside the nested block's own
    # transform. The other order scales and turns the move by that transform.
    assert "xform = geometryXform * xform;" in body
    assert "xform * geometryXform" not in body
    # A reference to the rebased definition is compensated inside its transform.
    assert "xform = xform * refCompensationXform;" in body


def test_rebase_replaces_locked_and_hidden_instances_too() -> None:
    # Without bIgnoreModes the delete fails after the definition has changed,
    # which leaves every instance of it moved.
    body = _body("static FrameShiftResult MutateDefinitionLocalFrame(")
    assert (
        "pDoc->DeleteObject( CRhinoObjRef(pDoc->RuntimeSerialNumber(), s.oldId), "
        "/*bQuiet*/ true, /*bIgnoreModes*/ true);"
    ) in body


def test_rewrite_leaves_no_temporary_objects_on_locked_layers() -> None:
    body = _body("static void RewriteDefinitionGeometry(")
    assert (
        "pDoc->DeleteObject(CRhinoObjRef(pDoc->RuntimeSerialNumber(), tid), "
        "/*bQuiet*/ true, /*bIgnoreModes*/ true);"
    ) in body


@pytest.mark.asyncio
async def test_descriptions_say_that_locked_instances_are_replaced(monkeypatch) -> None:
    tools = await _public_tools(monkeypatch)
    for name in ("rhino_block_rebase", "rhino_block_rebase_recursive"):
        assert "locked and hidden ones included, are replaced" in tools[name].description, name
