"""Contract tests for the Slice P2 selective `MCP_BRIDGE_ROUTES` table."""

from __future__ import annotations

import ast
import inspect
import textwrap

import pytest

from rook import dispatch_registry, mcp_bridge_routes, server
from rook.agent import tool_dispatcher
from rook.agent.external_mcp import (
    collect_wire_dispatch_evidence,
    reconcile_external_mcp,
)
from rook.mcp_bridge_routes import MCP_BRIDGE_ROUTES, McpBridgeRoute


def _remaining_server_case_labels() -> set[str]:
    src = textwrap.dedent(inspect.getsource(server._call_tool_dispatch))
    tree = ast.parse(src)
    return {
        node.value.value
        for node in ast.walk(tree)
        if isinstance(node, ast.MatchValue)
        and isinstance(node.value, ast.Constant)
        and isinstance(node.value.value, str)
    }


def test_mcp_bridge_routes_disjoint_from_handlers_and_remaining_cases():
    route_names = set(MCP_BRIDGE_ROUTES.keys())
    case_labels = _remaining_server_case_labels()
    handler_names = set(dispatch_registry.TOOL_HANDLERS.keys())

    assert route_names.isdisjoint(case_labels), (
        f"Routes still duplicated as match cases: {sorted(route_names & case_labels)}"
    )
    assert route_names.isdisjoint(handler_names)


def test_mcp_bridge_routes_excludes_agent_only_contained_and_custom_tools():
    excluded = {
        # Agent-only entries in tool_dispatcher.BRIDGE_ROUTES
        "rhino_command_prompt",
        "gh_groups",
        "gh_group_resize",
        # Explicitly inventoried / transformed / custom MCP tools
        "gh_create_component",
        "gh_connect",
        "gh_edit",
        "gh_inspect_output",
        "rhino_subd_to_brep",
        "rhino_block_info",
        "rhino_deselect",
        "rhino_curve_boolean_union",
        # Contained rc_* namespace
        "rc_ping",
        "rc_roads",
    }
    assert excluded.isdisjoint(MCP_BRIDGE_ROUTES.keys())
    assert not any(name.startswith("rc_") for name in MCP_BRIDGE_ROUTES)


def test_agent_bridge_routes_remains_tuple_valued():
    assert all(
        isinstance(val, tuple) and len(val) == 2 and all(isinstance(x, str) for x in val)
        for val in tool_dispatcher.BRIDGE_ROUTES.values()
    )


@pytest.mark.asyncio
async def test_mcp_bridge_route_call_shapes_preserve_historical_signatures(monkeypatch):
    recorded: list[tuple[tuple, dict]] = []

    async def fake_four_arg(endpoint, method="GET", data=None, port=None):
        recorded.append(((endpoint, method, data, port), {}))
        return {"success": True, "data": {"ok": True}}

    # Exact 4-arg fake without `timeout` or `**kwargs` must work cleanly
    monkeypatch.setattr(server, "call_rhino", fake_four_arg)

    # 1. POST + arguments (no port kwarg) -> e.g. rhino_select
    res = await server._call_tool_dispatch("rhino_select", {"ids": ["1"], "port": 9950})
    assert res == {"success": True, "data": {"ok": True}}
    assert recorded[-1] == (("/select", "POST", {"ids": ["1"]}, None), {})

    # 2. POST + arguments_or_empty (empty args -> {}) -> e.g. rhino_viewport
    await server._call_tool_dispatch("rhino_viewport", {})
    assert recorded[-1] == (("/viewport", "POST", {}, None), {})

    # 3. GET + none + forward_port=True -> e.g. rookbim_status
    await server._call_tool_dispatch("rookbim_status", {"port": 9951})
    assert recorded[-1] == (("/bim/status", "GET", None, 9951), {})

    # 4. GET + empty_dict + forward_port=True -> e.g. gh_errors
    await server._call_tool_dispatch("gh_errors", {"port": 9952})
    assert recorded[-1] == (("/gh/errors", "GET", {}, 9952), {})

    # 5. method=None + omit + forward_port=True -> e.g. rhino_ping
    await server._call_tool_dispatch("rhino_ping", {"port": 9953})
    assert recorded[-1] == (("/ping", "GET", None, 9953), {})

    # 6. DELETE + arguments -> e.g. rhino_layer_delete
    await server._call_tool_dispatch("rhino_layer_delete", {"name": "Default"})
    assert recorded[-1] == (("/layers", "DELETE", {"name": "Default"}, None), {})


@pytest.mark.asyncio
async def test_dispatch_mcp_bridge_route_exact_kwarg_forwarding():
    calls: list[tuple[tuple, dict]] = []

    async def recorder(*args, **kwargs):
        calls.append((args, kwargs))
        return {"success": True, "data": {}}

    await mcp_bridge_routes.dispatch_mcp_bridge_route(
        McpBridgeRoute("/ping", method=None, payload="omit", forward_port=True),
        {},
        9900,
        recorder,
    )
    assert calls[-1] == (("/ping",), {"port": 9900})

    await mcp_bridge_routes.dispatch_mcp_bridge_route(
        McpBridgeRoute("/layers", method=None, payload="omit", forward_port=False),
        {},
        9900,
        recorder,
    )
    assert calls[-1] == (("/layers",), {})

    await mcp_bridge_routes.dispatch_mcp_bridge_route(
        McpBridgeRoute("/objects", method="GET", payload="arguments_or_none", forward_port=False),
        {},
        None,
        recorder,
    )
    assert calls[-1] == (("/objects", "GET", None), {})


@pytest.mark.asyncio
async def test_p2_external_mcp_reconciliation_zero_errors():
    advertised = [t.name for t in await server.list_tools()]
    evidence = collect_wire_dispatch_evidence("rook.server")
    assert evidence.findings == ()
    assert set(MCP_BRIDGE_ROUTES.keys()) <= set(evidence.names)
    assert set(MCP_BRIDGE_ROUTES.keys()) <= server._dispatchable_tool_names()

    res = reconcile_external_mcp(advertised, evidence)
    assert [f for f in res.findings if f.code == "advertised_not_dispatchable"] == []
