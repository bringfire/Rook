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
    "rookcad_dwg_health": ("/cad/dwg-health", "POST", {"filePath": r"C:\proj\A-101.dwg"}),
    "rookcad_operation_receipt": ("/cad/operation-receipt", "POST", {}),
}

ROOKCAD_UI_SYNC_ROUTES = {
    "rookcad_select_entities": ("/cad/select-entities", "POST", {"handles": ["1A4F"]}),
    "rookcad_clear_selection": ("/cad/clear-selection", "POST", {}),
    "rookcad_zoom": ("/cad/zoom", "POST", {}),
}

ROOKCAD_HOST_MUTATE_ROUTES = {
    "rookcad_recover_dwg": ("/cad/recover-dwg", "POST", {"filePath": r"C:\proj\A-101.dwg", "inPlace": True}),
    "rookcad_manage_xref": ("/cad/manage-xref", "POST", {"action": "reload", "all": True}),
}

ROOKCAD_ALL_ROUTES = {**ROOKCAD_READONLY_ROUTES, **ROOKCAD_UI_SYNC_ROUTES, **ROOKCAD_HOST_MUTATE_ROUTES}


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

    for tool_name in ("rookcad_operation_receipt", "rookcad_recover_dwg", "rookcad_manage_xref"):
        op_id_schema = tools_by_name[tool_name].inputSchema["properties"]["operationId"]
        assert op_id_schema["maxLength"] == 64
        assert op_id_schema["pattern"] == "^[A-Za-z0-9._-]+$"


@pytest.mark.parametrize(
    "exc_factory",
    [
        lambda req: __import__("httpx").ReadTimeout("read timeout", request=req),
        lambda req: __import__("httpx").ReadError("conn dropped", request=req),
        lambda req: __import__("httpx").WriteError("write dropped", request=req),
        lambda req: __import__("httpx").CloseError("close dropped", request=req),
        lambda req: __import__("httpx").RemoteProtocolError("protocol drop", request=req),
    ],
)
@pytest.mark.parametrize("endpoint", ["/cad/recover-dwg", "/cad/manage-xref"])
def test_mutating_cad_routes_classify_post_send_disconnects_and_timeouts_as_indeterminate(
    monkeypatch, endpoint, exc_factory
):
    import httpx
    from rook import bridge

    monkeypatch.setattr(bridge, "_is_pid_alive", lambda pid: True)
    monkeypatch.setattr(bridge, "_is_port_listening", lambda host, port: True)

    req = httpx.Request("POST", f"http://127.0.0.1:9950{endpoint}")
    target = {
        "session": "s1",
        "processId": 7101,
        "port": 9950,
        "endpoint": endpoint,
        "method": "POST",
    }

    res = bridge.diagnose_bridge_failure(target, exc_factory(req))
    assert res["success"] is False
    data = res["data"]
    assert data["code"] == "rook_native_mutation_timeout_indeterminate"
    assert data["retryable"] is False
    assert data["outcome"] == "indeterminate"
    assert "rookcad_operation_receipt" in data["next_action"]

    # Dead PID after post-send transmit/timeout STILL stays indeterminate + attaches dead_host_evidence (#13).
    monkeypatch.setattr(bridge, "_is_pid_alive", lambda pid: False)
    dead_after_send = bridge.diagnose_bridge_failure(target, exc_factory(req))
    assert dead_after_send["data"]["code"] == "rook_native_mutation_timeout_indeterminate"
    assert dead_after_send["data"]["retryable"] is False
    assert dead_after_send["data"]["outcome"] == "indeterminate"
    assert dead_after_send["data"]["dead_host_evidence"] is True

    # Pre-send ConnectError with dead PID cleanly diagnoses rhino_session_dead.
    dead_connect = bridge.diagnose_bridge_failure(target, httpx.ConnectError("refused", request=req))
    assert dead_connect["data"]["code"] == "rhino_session_dead"


def test_readonly_cad_timeout_remains_retryable_request_timeout(monkeypatch):
    import httpx
    from rook import bridge

    monkeypatch.setattr(bridge, "_is_pid_alive", lambda pid: True)
    req = httpx.Request("POST", "http://127.0.0.1:9950/cad/dwg-health")
    target = {
        "session": "s1",
        "processId": 7101,
        "port": 9950,
        "endpoint": "/cad/dwg-health",
        "method": "POST",
    }
    res = bridge.diagnose_bridge_failure(target, httpx.ReadTimeout("slow audit", request=req))
    assert res["data"]["code"] == "rook_native_request_timeout"
    assert res["data"]["retryable"] is True


@pytest.mark.asyncio
@pytest.mark.parametrize("endpoint", ["/cad/recover-dwg", "/cad/manage-xref"])
@pytest.mark.parametrize(
    "response_kwargs",
    [
        {"status_code": 200, "headers": {"Content-Encoding": "gzip"}, "content": b"not-valid-gzip"},
        {"status_code": 200, "headers": {"Content-Type": "application/json"}, "content": b"{invalid-json"},
    ],
)
async def test_mutating_cad_decode_or_json_errors_return_indeterminate_not_retryable(
    monkeypatch, endpoint, response_kwargs
):
    import httpx
    from rook import bridge

    def handler(_request: httpx.Request) -> httpx.Response:
        return httpx.Response(**response_kwargs)

    real_native_client = bridge.native_client
    monkeypatch.setattr(
        bridge,
        "native_client",
        lambda **kwargs: real_native_client(transport=httpx.MockTransport(handler), **kwargs),
    )
    monkeypatch.setattr(
        bridge,
        "select_rhino_instance",
        lambda **kwargs: {
            "host": "127.0.0.1",
            "port": 9950,
            "processId": 7101,
            "pluginType": "native",
            "session": "s1",
        },
    )
    monkeypatch.setattr(bridge, "discover_instances", lambda: [
        {"host": "127.0.0.1", "port": 9950, "processId": 7101, "pluginType": "native", "session": "s1"},
    ])
    monkeypatch.setattr(bridge, "_is_pid_alive", lambda pid: True)

    res = await bridge.call_rhino(endpoint, method="POST", data={"operationId": "op-decode-1"})

    assert res["success"] is False
    data = res["data"]
    assert data["code"] == "rook_native_mutation_timeout_indeterminate"
    assert data["retryable"] is False
    assert data["outcome"] == "indeterminate"
    assert "rookcad_operation_receipt" in data["next_action"]
