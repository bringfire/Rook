"""``rhino_document_ops`` through the agents' ToolDispatcher.

The dispatcher keeps its own copy of the MCP server's action table. These tests
tie that copy to the published tool schema, so an action added there cannot be
missing here unnoticed.
"""

import asyncio
from unittest.mock import AsyncMock, patch

import pytest

from rook.agent.tool_dispatcher import ToolDispatcher
from rook.schemas.rhino_scene_and_blocks import RHINO_BLOCKS_AND_OPS_TOOLS

PATH = "C:/models/part.3dm"

# action -> (arguments besides the action, native endpoint, body sent)
EXPECTED = {
    "open": ({"path": PATH}, "/document/open", {"path": PATH}),
    "new": ({}, "/document/new", {}),
    "save": ({"path": PATH}, "/document/save", {"path": PATH}),
    "save_copy": ({"path": PATH}, "/document/save-copy", {"path": PATH}),
    "undo": ({}, "/undo", {}),
    "redo": ({}, "/redo", {}),
    "set_units": ({"units": "Meters"}, "/document/units", {"units": "Meters"}),
}


def _schema_properties():
    tool = next(t for t in RHINO_BLOCKS_AND_OPS_TOOLS if t.name == "rhino_document_ops")
    return tool.inputSchema["properties"]


def _dispatch(arguments, response=None):
    """Return (result, the calls that reached Rhino as endpoint, method, body, port)."""
    rhino = AsyncMock(return_value=response or {"success": True, "data": {}})
    with patch("rook.agent.tool_dispatcher.call_rhino", rhino):
        result = asyncio.run(ToolDispatcher().dispatch("rhino_document_ops", arguments))
    assert all(not call.kwargs for call in rhino.await_args_list)
    return result, [call.args for call in rhino.await_args_list]


@pytest.mark.parametrize("key", ["action", "operation"])
def test_every_action_in_the_schema_reaches_its_route(key):
    offered = _schema_properties()[key]["enum"]
    assert sorted(offered) == sorted(EXPECTED)

    for action in offered:
        arguments, endpoint, body = EXPECTED[action]
        result, calls = _dispatch({key: action, **arguments, "port": 9201})
        assert calls == [(endpoint, "POST", body, 9201)], (action, result)
        assert result["success"] is True


def test_save_small_reaches_rhino():
    _, calls = _dispatch({"action": "save", "path": PATH, "small": True})
    assert calls == [("/document/save", "POST", {"path": PATH, "small": True}, None)]


def test_open_never_passes_on_permission_to_discard_changes():
    # The native route takes 'discardChangesIn'; the tool does not offer it.
    _, calls = _dispatch({"action": "open", "path": PATH, "discardChangesIn": PATH})
    assert calls == [("/document/open", "POST", {"path": PATH}, None)]


@pytest.mark.parametrize("action", ["open", "save", "save_copy"])
def test_missing_path_is_refused_by_name(action):
    result, calls = _dispatch({"action": action})
    assert calls == []
    assert result["success"] is False
    assert "'path'" in result["data"] and result["data"].endswith(f"for {action}")


def test_unknown_action_is_refused_with_the_valid_ones():
    result, calls = _dispatch({"action": "close"})
    assert calls == []
    assert result["success"] is False
    assert "'close'" in result["data"]
    for action in _schema_properties()["action"]["enum"]:
        assert action in result["data"]


UNSAVED = {
    "errorCode": "unsaved_changes",
    "error": "Nothing was done: 'part.3dm' has unsaved changes and is still active.",
    "next_action": "Save it, then repeat this call.",
}
NO_FOLDER = {
    "errorCode": "folder_not_found",
    "error": "Nothing was saved: the folder does not exist: C:/models",
    "next_action": "Create that folder, then repeat the call.",
    "folder": "C:/models",
}
SAVE_FAILED = {
    "errorCode": "save_failed",
    "error": "Rhino could not write C:/models/part.3dm.",
    "next_action": "Save to a different path.",
    "reasonCode": 3,
}


@pytest.mark.parametrize("action, refusal", [
    ("open", UNSAVED), ("new", UNSAVED), ("save", SAVE_FAILED), ("save_copy", NO_FOLDER),
])
def test_structured_refusal_comes_back_unchanged(action, refusal):
    result, _ = _dispatch(
        {"action": action, **EXPECTED[action][0]},
        {"success": False, "data": dict(refusal)},
    )
    assert result == {"success": False, "data": refusal}
