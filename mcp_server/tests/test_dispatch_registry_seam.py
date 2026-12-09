"""Contract tests for the Slice P0 Strangler Fig dispatch & schema seam."""

from __future__ import annotations

import pytest
from mcp.types import Tool

from rook import dispatch_registry, server
from rook.agent.external_mcp import (
    collect_wire_dispatch_evidence,
    reconcile_external_mcp,
)
from rook.mcp_capability_gateway_contract import MCP_CAPABILITY_GATEWAY_NAMES


@pytest.fixture
def isolated_registry():
    """Keep TOOL_HANDLERS and EXTRACTED_SCHEMA_PROVIDERS isolated per test."""
    orig_handlers = dict(dispatch_registry.TOOL_HANDLERS)
    orig_providers = list(dispatch_registry.EXTRACTED_SCHEMA_PROVIDERS)
    try:
        yield dispatch_registry
    finally:
        dispatch_registry.TOOL_HANDLERS.clear()
        dispatch_registry.TOOL_HANDLERS.update(orig_handlers)
        dispatch_registry.EXTRACTED_SCHEMA_PROVIDERS.clear()
        dispatch_registry.EXTRACTED_SCHEMA_PROVIDERS.extend(orig_providers)


def test_duplicate_handler_registration_raises(isolated_registry):
    @isolated_registry.register_handler("p0_dup_tool")
    async def first(args, ctx):
        return {"success": True, "data": {}}

    with pytest.raises(ValueError, match="Duplicate handler registration"):

        @isolated_registry.register_handler("p0_dup_tool")
        async def second(args, ctx):
            return {"success": True, "data": {}}

    with pytest.raises(ValueError, match="Duplicate handler registration"):
        isolated_registry.register_handlers({"p0_dup_tool": first})


@pytest.mark.asyncio
async def test_registered_handler_and_schema_provider_integrate_with_server(
    isolated_registry, monkeypatch
):
    seen_calls: list[tuple[str, str, dict | None, int | None]] = []

    async def fake_call_rhino(endpoint, method="GET", data=None, port=None, **kwargs):
        seen_calls.append((endpoint, method, data, port))
        return {"success": True, "data": {"ok": True}}

    monkeypatch.setattr(server, "call_rhino", fake_call_rhino)

    @isolated_registry.register_handler("p0_probe_tool")
    async def handle_probe(arguments, ctx):
        return await ctx.call_rhino("/p0/probe", "POST", arguments, port=ctx.port)

    isolated_registry.register_schema_provider(
        lambda: [
            Tool(
                name="p0_probe_tool",
                description="P0 seam probe",
                inputSchema={"type": "object", "properties": {}},
            )
        ]
    )

    schemas = await server._all_tool_schemas()
    assert any(t.name == "p0_probe_tool" for t in schemas)
    assert "p0_probe_tool" in server._dispatchable_tool_names()

    res = await server._call_tool_dispatch("p0_probe_tool", {"x": 1, "port": 9999})
    assert res == {"success": True, "data": {"ok": True}}
    assert seen_calls == [("/p0/probe", "POST", {"x": 1}, 9999)]


@pytest.mark.asyncio
async def test_skip_post_tail_bypasses_telemetry_and_strips_sentinel(
    isolated_registry, monkeypatch
):
    phase_calls: list[object] = []
    obs_calls: list[str] = []

    class _FakePhaseTracker:
        def record_call(self, name):
            phase_calls.append(name)

    monkeypatch.setattr(server, "get_phase_tracker", lambda: _FakePhaseTracker())
    monkeypatch.setattr(
        server,
        "_record_observation",
        lambda tool_name, *args, **kwargs: obs_calls.append(tool_name),
    )

    @isolated_registry.register_handler("p0_skip_tail_tool")
    async def handle_skip(arguments, ctx):
        return {
            "success": True,
            "data": {"skipped": True},
            isolated_registry.SKIP_POST_TAIL_KEY: True,
        }

    res = await server._call_tool_dispatch("p0_skip_tail_tool", {})
    assert res == {"success": True, "data": {"skipped": True}}
    assert phase_calls == []
    assert obs_calls == []


@pytest.mark.asyncio
async def test_tail_effective_name_preserves_custom_and_explicit_none(
    isolated_registry, monkeypatch
):
    phase_calls: list[object] = []
    inject_names: list[object] = []
    obs_calls: list[str] = []

    class _FakePhaseTracker:
        def record_call(self, name):
            phase_calls.append(name)

    monkeypatch.setattr(server, "get_phase_tracker", lambda: _FakePhaseTracker())
    monkeypatch.setattr(
        server,
        "should_inject",
        lambda name, result: inject_names.append(name) or False,
    )
    monkeypatch.setattr(
        server,
        "_record_observation",
        lambda tool_name, *args, **kwargs: obs_calls.append(tool_name),
    )

    @isolated_registry.register_handler("p0_rename_tool")
    async def handle_rename(arguments, ctx):
        return {
            "success": True,
            "data": {},
            isolated_registry.TAIL_EFFECTIVE_NAME_KEY: arguments["override"],
        }

    res1 = await server._call_tool_dispatch("p0_rename_tool", {"override": "my_block"})
    res2 = await server._call_tool_dispatch("p0_rename_tool", {"override": None})

    assert dispatch_registry.TAIL_EFFECTIVE_NAME_KEY not in res1
    assert dispatch_registry.TAIL_EFFECTIVE_NAME_KEY not in res2
    assert phase_calls == ["my_block", None]
    assert inject_names == ["my_block", None]
    assert obs_calls == ["p0_rename_tool", "p0_rename_tool"]


@pytest.mark.asyncio
async def test_external_mcp_reconciliation_covers_all_advertised_and_gateways():
    advertised = [t.name for t in await server.list_tools()]
    evidence = collect_wire_dispatch_evidence("rook.server")
    assert MCP_CAPABILITY_GATEWAY_NAMES <= set(evidence.names)

    resolution = reconcile_external_mcp(advertised, evidence)
    not_dispatchable = [
        f.tool for f in resolution.findings if f.code == "advertised_not_dispatchable"
    ]
    assert not_dispatchable == []


def test_external_mcp_harvests_companion_files_relative_to_origin(
    tmp_path, monkeypatch
):
    server_file = tmp_path / "server.py"
    server_file.write_text(
        "from .handlers import sample\n"
        "from .mcp_bridge_routes import MCP_BRIDGE_ROUTES, dispatch_mcp_bridge_route\n"
        "from .dispatch_registry import TOOL_HANDLERS\n"
        "\n"
        "async def call_tool(name, arguments):\n"
        "    if name in META_TOOL_NAMES:\n"
        "        return await _handle_meta_tool(name, arguments)\n"
        "\n"
        "async def _call_tool_dispatch(name, arguments):\n"
        "    h = TOOL_HANDLERS.get(name)\n"
        "    if h is not None:\n"
        "        return await h(arguments, None)\n"
        "    r = MCP_BRIDGE_ROUTES.get(name)\n"
        "    if r is not None:\n"
        "        return await dispatch_mcp_bridge_route(r, arguments, None, None)\n"
        "    match name:\n"
        "        case 'inline_tool':\n"
        "            return 1\n",
        encoding="utf-8",
    )
    handlers_dir = tmp_path / "handlers"
    handlers_dir.mkdir()
    (handlers_dir / "sample.py").write_text(
        "from ..dispatch_registry import register_handler, register_handlers\n"
        "@register_handler('reg_a', 'reg_b')\n"
        "async def h(args, ctx): return {}\n"
        "register_handlers({'reg_c': h})\n",
        encoding="utf-8",
    )
    (tmp_path / "mcp_bridge_routes.py").write_text(
        "MCP_BRIDGE_ROUTES = {'route_x': object()}\n",
        encoding="utf-8",
    )
    (tmp_path / "mcp_capability_gateway_contract.py").write_text(
        "MCP_CAPABILITY_GATEWAY_NAMES = frozenset({'gw_one'})\n",
        encoding="utf-8",
    )

    class _Spec:
        origin = str(server_file)

    monkeypatch.setattr(
        "rook.agent.external_mcp.importlib.util.find_spec",
        lambda name: _Spec(),
    )
    ev = collect_wire_dispatch_evidence("synthetic.server")
    assert ev.findings == ()
    assert set(ev.names) == {
        "inline_tool",
        "reg_a",
        "reg_b",
        "reg_c",
        "route_x",
        "gw_one",
    }


def test_external_mcp_ignores_unwired_bridge_routes_and_unimported_handlers(
    tmp_path, monkeypatch
):
    server_file = tmp_path / "server.py"
    server_file.write_text(
        "from .handlers import wired\n"
        "\n"
        "async def _call_tool_dispatch(name, arguments):\n"
        "    h = TOOL_HANDLERS.get(name)\n"
        "    if h is not None:\n"
        "        return await h(arguments, None)\n"
        "    match name:\n"
        "        case 'inline_only':\n"
        "            return 1\n",
        encoding="utf-8",
    )
    handlers_dir = tmp_path / "handlers"
    handlers_dir.mkdir()
    (handlers_dir / "wired.py").write_text(
        "@register_handler('wired_tool')\n"
        "async def h(args, ctx): return {}\n",
        encoding="utf-8",
    )
    (handlers_dir / "orphan.py").write_text(
        "@register_handler('orphan_tool')\n"
        "async def h(args, ctx): return {}\n",
        encoding="utf-8",
    )
    (tmp_path / "mcp_bridge_routes.py").write_text(
        "MCP_BRIDGE_ROUTES = {'disconnected_route': object()}\n",
        encoding="utf-8",
    )

    class _Spec:
        origin = str(server_file)

    monkeypatch.setattr(
        "rook.agent.external_mcp.importlib.util.find_spec",
        lambda name: _Spec(),
    )
    ev = collect_wire_dispatch_evidence("synthetic.server.unwired")
    assert ev.findings == ()
    assert set(ev.names) == {"inline_only", "wired_tool"}

    # Even with handler files present, if TOOL_HANDLERS isn't wired in _call_tool_dispatch, ignore them.
    server_file.write_text(
        "from .handlers import wired\n"
        "async def _call_tool_dispatch(name, arguments):\n"
        "    match name:\n"
        "        case 'inline_only':\n"
        "            return 1\n",
        encoding="utf-8",
    )
    ev2 = collect_wire_dispatch_evidence("synthetic.server.nohandlers")
    assert set(ev2.names) == {"inline_only"}


def test_external_mcp_rejects_name_restricted_and_dead_lookups_and_type_checking_imports(
    tmp_path, monkeypatch
):
    server_file = tmp_path / "server.py"
    server_file.write_text(
        "from typing import TYPE_CHECKING\n"
        "from .handlers import load\n"
        "if TYPE_CHECKING:\n"
        "    from .handlers import typing_only\n"
        "\n"
        "async def _call_tool_dispatch(name, arguments):\n"
        "    if name == 'rhino_ping':\n"
        "        r = MCP_BRIDGE_ROUTES.get(name)\n"
        "        if r is not None:\n"
        "            return await dispatch_mcp_bridge_route(r, arguments, None, None)\n"
        "    dead_h = TOOL_HANDLERS.get(name)\n"
        "    match name:\n"
        "        case 'inline_only':\n"
        "            return 1\n",
        encoding="utf-8",
    )
    handlers_dir = tmp_path / "handlers"
    handlers_dir.mkdir()
    (handlers_dir / "load.py").write_text(
        "from . import staged\n"
        "@register_handler('load_tool')\n"
        "async def h(args, ctx): return {}\n",
        encoding="utf-8",
    )
    (handlers_dir / "staged.py").write_text(
        "@register_handler('staged_tool')\n"
        "async def h(args, ctx): return {}\n",
        encoding="utf-8",
    )
    (handlers_dir / "typing_only.py").write_text(
        "@register_handler('typing_tool')\n"
        "async def h(args, ctx): return {}\n",
        encoding="utf-8",
    )
    (tmp_path / "mcp_bridge_routes.py").write_text(
        "MCP_BRIDGE_ROUTES = {'rhino_ping': object(), 'other_route': object()}\n",
        encoding="utf-8",
    )

    class _Spec:
        origin = str(server_file)

    monkeypatch.setattr(
        "rook.agent.external_mcp.importlib.util.find_spec",
        lambda name: _Spec(),
    )

    # Restricted bridge lookup & dead handler lookup must NOT credit bridge routes or handlers.
    ev_restricted = collect_wire_dispatch_evidence("synthetic.server.restricted")
    assert set(ev_restricted.names) == {"inline_only"}

    # When both dispatch paths are genuinely wired, transitive runtime imports credit
    # `staged`, while `if TYPE_CHECKING:` (`typing_only`) stays excluded.
    server_file.write_text(
        "from typing import TYPE_CHECKING\n"
        "from .handlers import load\n"
        "if TYPE_CHECKING:\n"
        "    from .handlers import typing_only\n"
        "\n"
        "async def _call_tool_dispatch(name, arguments):\n"
        "    h = TOOL_HANDLERS.get(name)\n"
        "    if h is not None:\n"
        "        return await h(arguments, None)\n"
        "    r = MCP_BRIDGE_ROUTES.get(name)\n"
        "    if r is not None:\n"
        "        return await dispatch_mcp_bridge_route(r, arguments, None, None)\n"
        "    match name:\n"
        "        case 'inline_only':\n"
        "            return 1\n",
        encoding="utf-8",
    )
    ev_wired = collect_wire_dispatch_evidence("synthetic.server.transitive")
    assert set(ev_wired.names) == {
        "inline_only",
        "load_tool",
        "staged_tool",
        "rhino_ping",
        "other_route",
    }


@pytest.mark.asyncio
async def test_late_registration_refreshes_capability_index(isolated_registry):
    server._reset_capability_index_cache()
    try:
        idx_before = await server._get_capability_index()
        assert idx_before.read("p0_late_tool") is None

        @isolated_registry.register_handler("p0_late_tool")
        async def handle_late(arguments, ctx):
            return {"success": True, "data": {"late": True}}

        @isolated_registry.register_schema_provider
        def provide_late():
            return (
                Tool(
                    name="p0_late_tool",
                    description="Late-registered tool.",
                    inputSchema={"type": "object", "properties": {}},
                ),
            )

        idx_after = await server._get_capability_index()
        record = idx_after.read("p0_late_tool")
        assert record is not None
        assert record["name"] == "p0_late_tool"
        assert record["mcp_dispatchable"] is True
    finally:
        server._reset_capability_index_cache()


def test_external_mcp_root_init_stdlib_shadow_main_and_false_guards(
    tmp_path, monkeypatch
):
    pkg = tmp_path / "mypkg"
    pkg.mkdir()
    (pkg / "__init__.py").write_text("from mypkg.handlers import from_init\n", encoding="utf-8")
    (pkg / "logging.py").write_text("from mypkg.handlers import shadowed\n", encoding="utf-8")
    server_file = pkg / "server.py"
    server_file.write_text(
        "import logging\n"
        "if __name__ == '__main__':\n"
        "    from mypkg.handlers import main_only\n"
        "\n"
        "async def _call_tool_dispatch(name, arguments):\n"
        "    h = TOOL_HANDLERS.get(name)\n"
        "    if h is not None:\n"
        "        return await h(arguments, None)\n"
        "    if False:\n"
        "        r = MCP_BRIDGE_ROUTES.get(name)\n"
        "        return await dispatch_mcp_bridge_route(r, arguments, None, None)\n"
        "    match name:\n"
        "        case 'inline_only':\n"
        "            return 1\n",
        encoding="utf-8",
    )
    handlers_dir = pkg / "handlers"
    handlers_dir.mkdir()
    for stem, tool in [("from_init", "init_tool"), ("shadowed", "shadow_tool"), ("main_only", "main_tool")]:
        (handlers_dir / f"{stem}.py").write_text(
            f"@register_handler('{tool}')\nasync def h(args, ctx): return {{}}\n",
            encoding="utf-8",
        )
    (pkg / "mcp_bridge_routes.py").write_text("MCP_BRIDGE_ROUTES = {'dead_route': object()}\n", encoding="utf-8")

    class _Spec:
        origin = str(server_file)

    monkeypatch.setattr("rook.agent.external_mcp.importlib.util.find_spec", lambda name: _Spec())
    ev = collect_wire_dispatch_evidence("synthetic.mypkg.server")
    assert set(ev.names) == {"inline_only", "init_tool"}
