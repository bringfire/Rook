"""Contract & clean-subprocess seam tests for wired Rook × Speckle Phase 1 tools."""

from __future__ import annotations

import json
import subprocess
import sys
from pathlib import Path

import pytest

from rook import server, targeting
from rook.agent.external_mcp import collect_wire_dispatch_evidence
from rook.dispatch_registry import TOOL_HANDLERS
from rook.schemas.speckle import PHASE1_SPECKLE_TOOL_NAMES, SPECKLE_TOOLS


def test_bidirectional_parity_between_schemas_handlers_and_ast_evidence() -> None:
    schema_names = {tool.name for tool in SPECKLE_TOOLS}
    handler_speckle = {name for name in TOOL_HANDLERS if name.startswith("speckle_")}
    evidence = collect_wire_dispatch_evidence("rook.server")
    ast_speckle = {name for name in evidence.names if name.startswith("speckle_")}

    assert schema_names == PHASE1_SPECKLE_TOOL_NAMES
    assert handler_speckle == PHASE1_SPECKLE_TOOL_NAMES
    assert ast_speckle == PHASE1_SPECKLE_TOOL_NAMES


def test_fresh_process_startup_discovery_and_call_without_rhino(tmp_path: Path) -> None:
    userdata_parent = tmp_path / "EmptyAppData"
    userdata_parent.mkdir()
    data_root = tmp_path / "rook_data"
    data_root.mkdir()
    src_root = Path(__file__).resolve().parents[2] / "src"

    script = (
        "import asyncio, json\n"
        "from rook import server\n"
        "from rook.agent.external_mcp import collect_wire_dispatch_evidence\n"
        "from rook.dispatch_registry import TOOL_HANDLERS\n"
        "from rook.schemas.speckle import PHASE1_SPECKLE_TOOL_NAMES\n"
        "async def run():\n"
        "    tools = {t.name for t in await server.list_tools()}\n"
        "    speckle_listed = {n for n in tools if n.startswith('speckle_')}\n"
        "    speckle_handlers = {n for n in TOOL_HANDLERS if n.startswith('speckle_')}\n"
        "    ev = collect_wire_dispatch_evidence('rook.server')\n"
        "    speckle_ast = {n for n in ev.names if n.startswith('speckle_')}\n"
        "    assert speckle_listed == PHASE1_SPECKLE_TOOL_NAMES\n"
        "    assert speckle_handlers == PHASE1_SPECKLE_TOOL_NAMES\n"
        "    assert speckle_ast == PHASE1_SPECKLE_TOOL_NAMES\n"
        "    acc = await server.call_tool('speckle_accounts', {})\n"
        "    st = await server.call_tool('speckle_status', {})\n"
        "    print(json.dumps({'accounts': json.loads(acc[0].text), 'status': json.loads(st[0].text)}))\n"
        "asyncio.run(run())\n"
    )
    clean_env = {
        "PATH": "",
        "SYSTEMROOT": str(Path("C:/Windows")),
        "PYTHONPATH": str(src_root),
        "ROOK_MCP_TOOL_PROFILE": "readonly",
        "APPDATA": str(userdata_parent),
        "SPECKLE_USERDATA_PATH": str(userdata_parent),
        "ROOK_DATA_DIR": str(data_root),
    }
    proc = subprocess.run(
        [sys.executable, "-c", script],
        env=clean_env,
        capture_output=True,
        text=True,
        check=True,
    )
    payload = json.loads(proc.stdout.strip().splitlines()[-1])
    assert payload["accounts"]["accounts"] == []
    assert payload["status"]["duckdbAvailable"] is True
    assert payload["status"]["activePrincipal"] is None


@pytest.mark.asyncio
async def test_capability_index_domain_and_lean_gateway_discovery(
    monkeypatch: pytest.MonkeyPatch, tmp_path: Path
) -> None:
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "lean")
    monkeypatch.setenv("SPECKLE_USERDATA_PATH", str(tmp_path / "NoSpeckle"))
    monkeypatch.setenv("APPDATA", str(tmp_path / "NoAppData"))
    monkeypatch.delenv("ROOK_SPECKLE_SERVER", raising=False)
    monkeypatch.delenv("ROOK_SPECKLE_TOKEN", raising=False)

    idx = await server._get_capability_index()
    for name in PHASE1_SPECKLE_TOOL_NAMES:
        rec = idx.by_name[name]
        assert rec.domain == "speckle"
        assert rec.readonly_safe is True
        assert rec.mcp_dispatchable is True

    search_res = await server.call_tool(
        "rook_tools_search", {"query": "speckle", "domain": "speckle"}
    )
    search_data = json.loads(search_res[0].text)
    found_names = {item["name"] for item in search_data}
    assert found_names == PHASE1_SPECKLE_TOOL_NAMES

    call_res = await server.call_tool(
        "rook_tools_call",
        {"name": "speckle_status", "arguments": {}},
    )
    call_data = json.loads(call_res[0].text)
    assert call_data["duckdbAvailable"] is True


@pytest.mark.asyncio
async def test_host_independent_speckle_tools_reject_session_argument() -> None:
    for name in sorted(PHASE1_SPECKLE_TOOL_NAMES):
        policy = targeting.policy_for_tool(name)
        assert policy.requires_rhino is False
        assert policy.risk == "read"

    res = await server.call_tool("speckle_status", {"session": "any-session"})
    assert res[0].text.startswith("Error: ")
    err_data = json.loads(res[0].text[len("Error: ") :])
    assert err_data["error"] == "session_not_targetable"
