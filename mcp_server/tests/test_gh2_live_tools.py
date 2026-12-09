"""MCP-layer tests for the live Grasshopper 2 (Rhino 9+) tools."""

from __future__ import annotations

import asyncio
import json
from unittest.mock import AsyncMock

import pytest

from rook import bridge, mcp_tool_profiles, server, targeting

LIVE_GH2_ROUTES = {
    "gh2_status": ("/gh2/status", "POST"),
    "gh2_document": ("/gh2/document", "POST"),
    "gh2_library": ("/gh2/library", "POST"),
    "gh2_snapshot": ("/gh2/snapshot", "POST"),
    "gh2_inspect_output": ("/gh2/inspect-output", "POST"),
    "gh2_errors": ("/gh2/errors", "POST"),
    "gh2_edit": ("/gh2/edit", "POST"),
    "gh2_undo": ("/gh2/undo", "POST"),
    "gh2_create_script": ("/gh2/create-script", "POST"),
    "gh2_update_script": ("/gh2/update-script", "POST"),
    "gh2_bake": ("/gh2/bake", "POST"),
    "gh2_reference": ("/gh2/reference", "POST"),
    "gh2_cluster": ("/gh2/cluster", "POST"),
}

LIVE_GH2_READ_TOOLS = {
    "gh2_status",
    "gh2_library",
    "gh2_snapshot",
    "gh2_inspect_output",
    "gh2_errors",
}

LIVE_GH2_MUTATE_TOOLS = {
    "gh2_document",
    "gh2_edit",
    "gh2_undo",
    "gh2_create_script",
    "gh2_update_script",
    "gh2_bake",
    "gh2_reference",
    "gh2_cluster",
}

SAMPLE_ARGS = {
    "gh2_status": {"operation_id": "op-1"},
    "gh2_document": {"action": "new"},
    "gh2_library": {"query": "slider", "max_bytes": 32768},
    "gh2_snapshot": {"doc_identity": "11111111-1111-1111-1111-111111111111"},
    "gh2_inspect_output": {"object_id": "22222222-2222-2222-2222-222222222222", "param_name_or_index": 1},
    "gh2_errors": {"severity": "error"},
    "gh2_edit": {
        "doc_identity": "11111111-1111-1111-1111-111111111111",
        "expected_epoch": 1,
        "ops": [{"op": "move", "object_id": "22222222-2222-2222-2222-222222222222", "x": 10, "y": 20}],
        "timeout_ms": 45000,
    },
    "gh2_undo": {
        "doc_identity": "11111111-1111-1111-1111-111111111111",
        "expected_epoch": 2,
        "direction": "undo",
    },
    "gh2_create_script": {
        "doc_identity": "11111111-1111-1111-1111-111111111111",
        "expected_epoch": 2,
        "language": "python3",
        "title": "Adder",
        "body": "Sum = float(A) + float(B)",
        "inputs": [{"name": "A", "access": "item", "type_hint": "double"}, {"name": "B", "access": "item"}],
        "outputs": [{"name": "Sum", "access": "item"}],
    },
    "gh2_update_script": {
        "doc_identity": "11111111-1111-1111-1111-111111111111",
        "expected_epoch": 3,
        "object_id": "22222222-2222-2222-2222-222222222222",
        "body": "Sum = float(A) * 2.0",
    },
    "gh2_bake": {
        "doc_identity": "11111111-1111-1111-1111-111111111111",
        "expected_epoch": 2,
        "object_ids": ["22222222-2222-2222-2222-222222222222"],
        "bake_key": "k1",
    },
    "gh2_reference": {
        "doc_identity": "11111111-1111-1111-1111-111111111111",
        "expected_epoch": 2,
        "action": "set",
        "object_id": "22222222-2222-2222-2222-222222222222",
        "rhino_object_ids": ["33333333-3333-3333-3333-333333333333"],
    },
    "gh2_cluster": {
        "doc_identity": "11111111-1111-1111-1111-111111111111",
        "expected_epoch": 2,
        "action": "create",
        "object_ids": ["22222222-2222-2222-2222-222222222222"],
        "name": "MyCluster",
    },
}


def _rhino9_instance(port: int = 64216, pid: int = 26740, *, gh2_ready: bool = True, include_domain: bool = True) -> dict:
    domain_summary = (
        [{"domainId": "gh2.bridge", "ready": gh2_ready, "state": "ready" if gh2_ready else "not_loaded", "reasonCode": "gh2_bridge_registered" if gh2_ready else "gh2_bridge_not_registered"}]
        if include_domain
        else []
    )
    caps: dict = {
        "hostGenerationId": "gen-r9-test",
        "rhinoMajorVersion": 9,
        "rhinoVersion": "9.1",
    }
    if include_domain:
        caps["domainSummary"] = domain_summary
    return {
        "host": "127.0.0.1",
        "port": port,
        "processId": pid,
        "pluginType": "native",
        "rhinoMajorVersion": 9,
        "rhinoVersion": "9.1",
        "capabilities": caps,
    }


def _rhino8_instance(port: int = 19876, pid: int = 18000) -> dict:
    return {
        "host": "127.0.0.1",
        "port": port,
        "processId": pid,
        "pluginType": "native",
        "capabilities": {
            "hostGenerationId": "gen-r8-legacy",
        },
    }


def test_live_gh2_tool_policies_and_profiles(monkeypatch):
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "full")
    full_names = {t.name for t in asyncio.run(server.list_tools())}
    assert set(LIVE_GH2_ROUTES) <= full_names

    assert LIVE_GH2_READ_TOOLS <= mcp_tool_profiles.PUBLIC_READONLY_TOOL_NAMES
    assert LIVE_GH2_MUTATE_TOOLS.isdisjoint(mcp_tool_profiles.PUBLIC_READONLY_TOOL_NAMES)

    for name in LIVE_GH2_READ_TOOLS:
        pol = targeting.policy_for_tool(name)
        assert (pol.requires_rhino, pol.risk) == (True, "read")

    for name in LIVE_GH2_MUTATE_TOOLS:
        pol = targeting.policy_for_tool(name)
        assert (pol.requires_rhino, pol.risk) == (True, "mutate")


def test_create_script_description_states_body_inside_runscript(monkeypatch):
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "full")
    tools = {t.name: t for t in asyncio.run(server.list_tools())}
    desc = tools["gh2_create_script"].description
    assert "RunScript" in desc
    assert "python3" in desc
    assert "'list'" in desc and "'tree'" in desc

    props = tools["gh2_create_script"].inputSchema["properties"]
    assert props["language"]["enum"] == ["csharp", "python3"]
    in_props = props["inputs"]["items"]["properties"]
    assert in_props["access"]["enum"] == ["item", "list", "tree"]
    assert "Point3d" in in_props["type_hint"]["enum"]
    assert len(in_props["type_hint"]["enum"]) == 19

    upd_props = tools["gh2_update_script"].inputSchema["properties"]
    assert upd_props["disconnect_removed_pins"]["type"] == "boolean"
    assert upd_props["pin_ops"]["items"]["properties"]["action"]["enum"] == ["add", "remove", "rename", "update"]


def test_readonly_blocks_all_4_mutators_direct_and_gateway(monkeypatch):
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "readonly")
    monkeypatch.setattr(targeting, "discover_instances", lambda: [_rhino9_instance()])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [_rhino9_instance()])
    mock_call = AsyncMock(return_value={"success": True, "data": {}})
    monkeypatch.setattr(server, "call_rhino", mock_call)

    for name in LIVE_GH2_MUTATE_TOOLS:
        res_direct = asyncio.run(server.call_tool(name, dict(SAMPLE_ARGS[name])))
        assert res_direct[0].text.startswith("Error: ")
        payload_direct = json.loads(res_direct[0].text[len("Error: "):])
        assert payload_direct["code"] == "tool_profile_blocked"

        res_gw = asyncio.run(server.call_tool("rook_tools_call", {"name": name, "arguments": dict(SAMPLE_ARGS[name])}))
        assert res_gw[0].text.startswith("Error: ")
        payload_gw = json.loads(res_gw[0].text[len("Error: "):])
        assert payload_gw["code"] == "tool_profile_blocked"

    mock_call.assert_not_called()


def test_rhino8_target_refused_before_http_dispatch(monkeypatch):
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "full")
    inst8 = _rhino8_instance()
    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst8])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [inst8])
    mock_call = AsyncMock(return_value={"success": True, "data": {}})
    monkeypatch.setattr(server, "call_rhino", mock_call)

    res = asyncio.run(server.call_tool("gh2_status", {}))
    assert res[0].text.startswith("Error: ")
    payload = json.loads(res[0].text[len("Error: "):])
    assert payload["error"] == "gh2_requires_rhino_9"
    mock_call.assert_not_called()


def test_all_9_tools_dispatch_to_rhino9_and_lean_gateway(monkeypatch):
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "full")
    inst9 = _rhino9_instance()
    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst9])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [inst9])

    calls: list[tuple] = []

    async def fake_call_rhino(endpoint, method="GET", data=None, port=None, timeout=None, **_kwargs):
        calls.append((endpoint, method, data, port, timeout))
        return {"success": True, "data": {"endpoint": endpoint, "ok": True}}

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)

    for tool_name, (expected_ep, expected_method) in LIVE_GH2_ROUTES.items():
        calls.clear()
        res = asyncio.run(server.call_tool(tool_name, dict(SAMPLE_ARGS[tool_name])))
        body = json.loads(res[0].text)
        assert body["endpoint"] == expected_ep
        assert len(calls) == 1
        ep, meth, payload, _port, timeout = calls[0]
        assert (ep, meth) == (expected_ep, expected_method)
        assert payload["host_generation_id"] == "gen-r9-test"
        if tool_name == "gh2_edit":
            assert timeout == pytest.approx(60.0)

    # Also verify lean profile gateway discovery & call works
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "lean")
    server._reset_capability_index_cache()
    search_res = asyncio.run(server.call_tool("rook_tools_search", {"query": "gh2_inspect_output"}))
    search_data = json.loads(search_res[0].text)
    assert any(item["name"] == "gh2_inspect_output" for item in search_data)

    calls.clear()
    gw_res = asyncio.run(server.call_tool("rook_tools_call", {"name": "gh2_library", "arguments": {"query": "line"}}))
    gw_data = json.loads(gw_res[0].text)
    assert gw_data["endpoint"] == "/gh2/library"
    assert calls[0][2]["query"] == "line"


def test_rhino9_gh2_domain_not_ready_blocks_operations_but_allows_status(monkeypatch):
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "full")
    for inst in (
        _rhino9_instance(gh2_ready=False, include_domain=True),
        _rhino9_instance(include_domain=False),
    ):
        monkeypatch.setattr(targeting, "discover_instances", lambda inst=inst: [inst])
        monkeypatch.setattr(bridge, "discover_instances", lambda inst=inst: [inst])
        mock_call = AsyncMock(return_value={"success": True, "data": {"ok": True}})
        monkeypatch.setattr(server, "call_rhino", mock_call)

        res_edit = asyncio.run(server.call_tool("gh2_edit", dict(SAMPLE_ARGS["gh2_edit"])))
        assert res_edit[0].text.startswith("Error: ")
        payload = json.loads(res_edit[0].text[len("Error: "):])
        assert payload["error"] == "gh2_bridge_not_ready"
        mock_call.assert_not_called()

        res_status = asyncio.run(server.call_tool("gh2_status", {}))
        assert not res_status[0].text.startswith("Error: ")
        mock_call.assert_called_once()


def test_gh2_preflight_fails_closed_without_discovered_instances(monkeypatch):
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "full")
    monkeypatch.setattr(targeting, "discover_instances", lambda: [])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [])
    mock_call = AsyncMock(return_value={"success": True, "data": {}})
    monkeypatch.setattr(server, "call_rhino", mock_call)

    res = asyncio.run(server.call_tool("gh2_status", {}))
    assert res[0].text.startswith("Error: ")
    payload = json.loads(res[0].text[len("Error: "):])
    assert payload["error"] == "no_rhino_instance"

    empty_err, _, _ = bridge.check_gh2_host_preflight(endpoint="/gh2/status")
    assert empty_err is not None
    assert empty_err["success"] is False
    assert empty_err["data"]["error"] == "rhino_not_connected"
    assert empty_err["data"]["changed"] is False

    # Also fail closed when discovered instances do not match the requested port
    inst9 = _rhino9_instance(port=19999)
    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst9])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [inst9])
    err_res, _gen, _port = bridge.check_gh2_host_preflight(endpoint="/gh2/status", port=18888)
    assert err_res is not None
    assert err_res["success"] is False
    assert err_res["data"]["error"] == "gh2_host_not_found"
    assert err_res["data"]["changed"] is False
    mock_call.assert_not_called()


def test_gh2_snapshot_schema_includes_wires_only(monkeypatch):
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "full")
    tools = {t.name: t for t in asyncio.run(server.list_tools())}
    props = tools["gh2_snapshot"].inputSchema["properties"]
    assert props["wires_only"]["type"] == "boolean"


def test_gh2_live_dispatch_pins_verified_instance_and_requires_host_gen(monkeypatch):
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "full")
    inst9 = _rhino9_instance()
    seen_verified: list[dict | None] = []

    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst9])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [inst9])

    async def fake_bridge_call_rhino(endpoint, method="GET", data=None, port=None, process_id=None, timeout=None, verified_instance=None):
        seen_verified.append(verified_instance)
        return {"success": True, "data": {"ok": True}}

    monkeypatch.setattr(server, "_bridge_call_rhino", fake_bridge_call_rhino)
    res = asyncio.run(server.call_tool("gh2_edit", dict(SAMPLE_ARGS["gh2_edit"])))
    assert not res[0].text.startswith("Error: ")
    assert len(seen_verified) == 1 and seen_verified[0] == inst9

    # Missing hostGenerationId on non-status /gh2/* route must fail closed before HTTP dispatch
    inst_no_gen = _rhino9_instance()
    inst_no_gen["capabilities"].pop("hostGenerationId")
    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst_no_gen])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [inst_no_gen])
    seen_verified.clear()
    res_no_gen = asyncio.run(server.call_tool("gh2_edit", dict(SAMPLE_ARGS["gh2_edit"])))
    assert res_no_gen[0].text.startswith("Error: ")
    err_payload = json.loads(res_no_gen[0].text[len("Error: "):])
    assert err_payload["error"] == "gh2_host_generation_missing"
    assert err_payload["changed"] is False
    assert seen_verified == []

    # M7: Duplicate native host:port with different PIDs must fail closed in GH2 preflight
    inst_dup_1 = _rhino9_instance(port=19999)
    inst_dup_2 = _rhino9_instance(port=19999)
    inst_dup_2["processId"] = 99998
    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst_dup_1, inst_dup_2])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [inst_dup_1, inst_dup_2])
    seen_verified.clear()
    res_dup = asyncio.run(server.call_tool("gh2_edit", dict(SAMPLE_ARGS["gh2_edit"], port=19999)))
    assert res_dup[0].text.startswith("Error: ")
    dup_payload = json.loads(res_dup[0].text[len("Error: "):])
    assert dup_payload["error"] == "ambiguous_native_bridge"
    assert dup_payload["changed"] is False
    assert seen_verified == []


def test_slice2_phase22_snapshot_inspect_and_edit_schemas(monkeypatch):
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "full")
    tools = {t.name: t for t in asyncio.run(server.list_tools())}

    snap_props = tools["gh2_snapshot"].inputSchema["properties"]
    assert snap_props["include_script_source"]["type"] == "boolean"
    assert snap_props["object_ids"]["type"] == "array"

    insp_props = tools["gh2_inspect_output"].inputSchema["properties"]
    assert insp_props["include_metadata"]["type"] == "boolean"

    edit_desc = tools["gh2_edit"].description
    for op_name in (
        "set_panel",
        "set_toggle",
        "set_colour",
        "set_value_picker",
        "set_persistent_data",
        "set_modifiers",
        "set_preview",
    ):
        assert op_name in edit_desc


def test_slice2_phase25_groups_clusters_and_traversal_schemas(monkeypatch):
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "full")
    tools = {t.name: t for t in asyncio.run(server.list_tools())}

    cluster_tool = tools["gh2_cluster"]
    cluster_props = cluster_tool.inputSchema["properties"]
    assert cluster_props["action"]["enum"] == ["create", "explode"]
    assert cluster_props["object_ids"]["type"] == "array"
    assert cluster_props["cluster_id"]["type"] == "string"
    assert cluster_props["name"]["type"] == "string"
    assert cluster_props["max_bytes"]["type"] == "integer"

    edit_desc = tools["gh2_edit"].description
    for op_name in ("create_group", "update_group", "remove_group"):
        assert op_name in edit_desc

    for read_name in ("gh2_snapshot", "gh2_inspect_output", "gh2_errors"):
        props = tools[read_name].inputSchema["properties"]
        assert props["cluster_id"]["type"] == "string"
        assert props["cluster_path"]["type"] == "array"
        assert props["cluster_path"]["maxItems"] == 8


def test_gh2_live_http_timeout_keeps_15s_margin_over_managed_deadline(monkeypatch):
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "full")
    inst9 = _rhino9_instance()
    monkeypatch.setattr(targeting, "discover_instances", lambda: [inst9])
    monkeypatch.setattr(bridge, "discover_instances", lambda: [inst9])

    timeouts: list[float | None] = []

    async def fake_call_rhino(endpoint, method="GET", data=None, port=None, timeout=None, **_kwargs):
        timeouts.append(timeout)
        return {"success": True, "data": {"ok": True}}

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)

    for timeout_ms, expected_http_s in (
        (None, 45.0),
        (500, 30.0),
        (30_000, 45.0),
        (45_000, 60.0),
        (105_000, 120.0),
        (200_000, 120.0),
    ):
        timeouts.clear()
        args = {"doc_identity": "doc-1", "expected_epoch": 1, "ops": []}
        if timeout_ms is not None:
            args["timeout_ms"] = timeout_ms
        asyncio.run(server.call_tool("gh2_edit", args))
        assert len(timeouts) == 1
        assert timeouts[0] == pytest.approx(expected_http_s)
