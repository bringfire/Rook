"""Source-level guards for where a linked block lands.

The native plug-in only runs inside Rhino; these tests pin the statements. The
behavioural counterpart is in ``test_block_link_live.py``.
"""

from __future__ import annotations

import pytest

from .test_layer_object_tools_native_source import (
    NATIVE,
    _extract_function,
    _public_tools,
    _read,
)


def _link() -> str:
    source = _read(NATIVE / "Handlers" / "BlocksHandler.cpp")
    return " ".join(_extract_function(source, "void HandleBlockLink(").split())


def test_a_linked_definition_keeps_the_coordinates_of_its_file() -> None:
    # Rhino reloads a linked file in the file's own coordinates. A definition
    # stored any other way moves at the next refresh or reopen.
    body = _link()
    assert "updateType == ON_InstanceDefinition::IDEF_UPDATE_TYPE::Static" in body
    assert "dupGeom->Transform(" not in body


def test_the_base_point_is_applied_once() -> None:
    body = _link()
    # The definition of a static link already starts at the base point.
    assert "? insertionPoint - ON_3dPoint::Origin : insertionPoint - basePoint" in body


def test_the_base_point_fits_the_geometry_that_is_kept() -> None:
    body = _link()
    assert "g->BoundingBox()" not in body
    assert body.index("docResidentObjects.Append(docObj);") < body.index("kept.Add(*docObj);")
    assert "kept.Box().IsValid() ? kept.Box().Min() : ON_3dPoint::Origin" in body
    assert "kept.WriteTo(wr.data);" in body


@pytest.mark.asyncio
async def test_the_description_says_where_the_block_lands(monkeypatch) -> None:
    tools = await _public_tools(monkeypatch)
    schema = tools["rhino_block_link"].inputSchema["properties"]["insertionPoint"]
    assert "minimum corner" in schema["description"]
    assert "No instance is placed without it" in schema["description"]
