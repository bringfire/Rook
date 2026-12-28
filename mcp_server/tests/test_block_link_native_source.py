"""Source-level guards for how a file is linked as a block.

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


def _source() -> str:
    return _read(NATIVE / "Handlers" / "BlocksHandler.cpp")


def _link() -> str:
    return " ".join(_extract_function(_source(), "void HandleBlockLink(").split())


def _in_order(body: str, *parts: str) -> None:
    at = -1
    for part in parts:
        found = body.find(part, at + 1)
        assert found > at, f"{part!r} is missing or out of order"
        at = found


def test_rhino_loads_the_file_the_way_a_refresh_does() -> None:
    # Rhino applies the file's base point, units and nested blocks. A copy made
    # any other way moves, or gains objects, at the next refresh.
    body = _link()
    refresh = " ".join(_extract_function(_source(), "void HandleBlockRefresh(").split())
    call = "UpdateLinkedInstanceDefinition( "
    assert call in body and call in refresh
    assert "AddGeometryToDoc(" not in body
    assert "TransformObject(" not in body
    # The same way for every type, static included.
    assert "UPDATE_TYPE::Static)" not in body


def test_the_instance_is_placed_by_what_was_loaded() -> None:
    _in_order(
        _link(),
        "UpdateLinkedInstanceDefinition(",
        "ReadDefinitionBounds(",
        "TranslationTransformation(insertionPoint - loaded.Box().Min())",
        "CreateInstanceObject(",
    )


def test_a_file_that_cannot_be_linked_is_refused_before_anything_changes() -> None:
    # Rhino's loader shows a message box for a damaged file, quiet or not.
    _in_order(_link(), "model.Read(", "HasOwnGeometry(model)", "UndoTransaction transaction(")


def test_a_failure_takes_everything_back() -> None:
    body = _link()
    assert "UndoScope" not in body
    _in_order(
        body,
        "DispatchDrainSuspension noOtherRequests;",
        "UndoTransaction transaction(",
        "AddInstanceDefinition(",
        "UpdateLinkedInstanceDefinition(",
        "CreateInstanceObject(",
        "if (!inst) throw",
        "transaction.Commit();",
        "catch (const std::exception& ex)",
        "transaction.RollBack()",
        "throw std::runtime_error(",
    )


@pytest.mark.asyncio
async def test_the_description_says_where_the_block_lands(monkeypatch) -> None:
    tool = (await _public_tools(monkeypatch))["rhino_block_link"]
    point = tool.inputSchema["properties"]["insertionPoint"]["description"]
    assert "minimum corner" in point
    assert "No instance is placed without it" in point
    assert "model base point" in point
    assert "converted to the document's units" in tool.description
    assert "only lights is refused" in tool.description
