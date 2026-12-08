"""MCP-layer tests for RookCAD Slice 1 + Slice 2 tool surface and Py.NET helpers."""

from __future__ import annotations

import json
import os
import sys
from types import SimpleNamespace
from unittest.mock import AsyncMock, patch

import pytest

sys.path.insert(0, os.path.join(os.path.dirname(__file__), "..", "src"))

from rook import rookcad_pynet_helpers, server, targeting
from rook.agent import tool_dispatcher, tool_groups
from rook.mcp_tool_profiles import PUBLIC_LEAN_TOOL_NAMES, PUBLIC_READONLY_TOOL_NAMES

ROOKCAD_READONLY_ROUTES = {
    "rookcad_status": ("/cad/status", "GET", None),
    "rookcad_active_document": ("/cad/active-document", "GET", None),
    "rookcad_xrefs": ("/cad/xrefs", "POST", {}),
    "rookcad_query_entities": ("/cad/query-entities", "POST", {}),
    "rookcad_entity_info": ("/cad/entity-info", "POST", {"handle": "1A4F"}),
    "rookcad_capture": ("/cad/capture", "POST", {}),
}

ROOKCAD_UI_SYNC_ROUTES = {
    "rookcad_select_entities": ("/cad/select-entities", "POST", {"handles": ["1A4F"]}),
    "rookcad_clear_selection": ("/cad/clear-selection", "POST", {}),
    "rookcad_zoom": ("/cad/zoom", "POST", {}),
}

ROOKCAD_ALL_ROUTES = {**ROOKCAD_READONLY_ROUTES, **ROOKCAD_UI_SYNC_ROUTES}


@pytest.fixture(autouse=True)
def fake_rhino_discovery(monkeypatch):
    monkeypatch.setattr(targeting, "discover_instances", lambda: [
        {"host": "127.0.0.1", "port": 9950, "processId": 7101, "pluginType": "native"},
    ])


async def _tools_by_name():
    tools = await server.list_tools()
    return {tool.name: tool for tool in tools}


def _normalize_call_rhino_args(call_args) -> tuple:
    args = list(call_args.args)
    kwargs = dict(call_args.kwargs)
    endpoint = args[0]
    method = args[1] if len(args) >= 2 else kwargs.get("method", "GET")
    data = args[2] if len(args) >= 3 else kwargs.get("data", None)
    port = args[3] if len(args) >= 4 else kwargs.get("port", None)
    return (endpoint, method, data, port)


@pytest.mark.asyncio
async def test_all_rookcad_tools_registered_and_profiled_correctly():
    tools = await _tools_by_name()

    for name in ROOKCAD_ALL_ROUTES:
        assert name in tools
        assert name not in PUBLIC_LEAN_TOOL_NAMES
        schema = tools[name].inputSchema
        assert schema["type"] == "object"
        assert schema["additionalProperties"] is False
        assert "port" in schema["properties"]
        policy = targeting.policy_for_tool(name)
        assert policy.requires_rhino is True
        if name in ROOKCAD_READONLY_ROUTES:
            assert name in PUBLIC_READONLY_TOOL_NAMES
            assert policy.risk == "read"
        else:
            assert name not in PUBLIC_READONLY_TOOL_NAMES
            assert policy.risk == "mutate"


@pytest.mark.asyncio
async def test_rookcad_tool_groups_and_capability_index():
    assert set(tool_groups.TOOL_GROUPS["rookcad"]) == set(ROOKCAD_ALL_ROUTES)
    assert set(tool_groups.TOOL_GROUPS["rookcad_readonly"]) == set(ROOKCAD_READONLY_ROUTES)
    assert "rookcad_readonly" in tool_groups.READONLY_ALLOWED_GROUPS
    index = await server._get_capability_index()
    for name in ROOKCAD_ALL_ROUTES:
        assert index.by_name[name].domain == "cad"


@pytest.mark.asyncio
@pytest.mark.parametrize("name,spec", list(ROOKCAD_ALL_ROUTES.items()))
async def test_rookcad_direct_meta_and_agent_dispatch(name, spec):
    endpoint, method, payload_arg = spec
    call_args = dict(payload_arg) if payload_arg is not None else {}

    with patch.object(server, "call_rhino", new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {"ok": True}}
        await server.call_tool(name, call_args)
        assert _normalize_call_rhino_args(mock.call_args) == (endpoint, method, payload_arg, None)

    with patch.object(server, "call_rhino", new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {"ok": True}}
        res = await server.call_tool("rook_tools_call", {"name": name, "arguments": call_args})
        payload = json.loads(res[0].text)
        assert payload == {"ok": True}
        assert _normalize_call_rhino_args(mock.call_args) == (endpoint, method, payload_arg, None)

    with patch.object(tool_dispatcher, "call_rhino", new_callable=AsyncMock) as mock:
        mock.return_value = {"success": True, "data": {"ok": True}}
        await tool_dispatcher.ToolDispatcher(port=9950).dispatch(name, call_args)
        expected_agent_data = (payload_arg or None) if method == "POST" else None
        assert _normalize_call_rhino_args(mock.call_args) == (endpoint, method, expected_agent_data, 9950)


def test_rookcad_pynet_helpers_document_lock_transaction_enum_and_xdata():
    events = []

    class FakeLock:
        def Dispose(self):
            events.append("lock_disposed")

    class FakeDoc:
        def LockDocument(self, *args):
            events.append(("locked", args))
            return FakeLock()

    with rookcad_pynet_helpers.document_lock(FakeDoc()):
        events.append("inside_lock")
    assert events == [("locked", ()), "inside_lock", "lock_disposed"]

    tr_events = []

    class FakeTx:
        def Commit(self):
            tr_events.append("commit")

        def Abort(self):
            tr_events.append("abort")

        def Dispose(self):
            tr_events.append("dispose")

    class FakeDb:
        class _TM:
            def StartTransaction(self):
                return FakeTx()

        TransactionManager = _TM()

    with rookcad_pynet_helpers.transaction(FakeDb(), commit=True):
        pass
    with pytest.raises(RuntimeError):
        with rookcad_pynet_helpers.transaction(FakeDb(), commit=True):
            raise RuntimeError("boom")
    assert tr_events == ["commit", "dispose", "abort", "dispose"]

    class FakeEnum:
        Resolved = 1
        Unloaded = 2

    assert rookcad_pynet_helpers.enum_value(FakeEnum, "resolved") == 1

    class FakeExt:
        @staticmethod
        def CapturePreviewImage(doc, w, h):
            return (doc, w, h)

    assert rookcad_pynet_helpers.call_extension(FakeExt, "CapturePreviewImage", "doc1", 640, 480) == ("doc1", 640, 480)

    rb = SimpleNamespace(
        AsArray=lambda: [
            SimpleNamespace(TypeCode=1001, Value="ROOK"),
            SimpleNamespace(TypeCode=1000, Value="UNIT_101"),
        ],
        Dispose=lambda: events.append("rb_disposed"),
    )
    fake_obj = SimpleNamespace(XData=rb)
    assert rookcad_pynet_helpers.iter_xdata(fake_obj) == [("ROOK", [(1000, "UNIT_101")])]
    assert "rb_disposed" in events

    with pytest.raises(ValueError, match="DocumentLockMode"):
        with rookcad_pynet_helpers.document_lock(FakeDoc(), command_name="TEST"):
            pass

    with pytest.raises(ValueError, match="DocumentLockMode"):
        with rookcad_pynet_helpers.document_lock(FakeDoc(), prompt_if_fails=True):
            pass


@pytest.mark.asyncio
async def test_rookcad_slice2_schema_hardening_fields():
    tools_by_name = await _tools_by_name()

    xrefs_props = tools_by_name["rookcad_xrefs"].inputSchema["properties"]
    assert "includeInsertions" in xrefs_props
    assert "limit" in xrefs_props
    assert "offset" in xrefs_props
    assert "maxInsertionsPerXref" in xrefs_props

    entity_info_props = tools_by_name["rookcad_entity_info"].inputSchema["properties"]
    assert "space" in entity_info_props
    assert ">" in entity_info_props["hostXrefHandle"]["description"]
