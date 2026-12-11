"""Contract tests for the Slice P1 domain-split `rook.schemas` catalog."""

from __future__ import annotations

import pytest

from rook import server
from rook.mcp_capability_gateway_contract import MCP_CAPABILITY_GATEWAY_NAMES
from rook.schemas import build_builtin_tool_schemas
from rook.schemas.contained_rc import CONTAINED_RC_TOOLS
from rook.schemas.speckle import PHASE2B2A_SPECKLE_TOOL_NAMES, SPECKLE_TOOLS
from rook.tool_lifecycle import ROADCREATOR_TOOL_NAMES


def test_builtin_schemas_have_unique_names_and_exact_rc_inventory():
    builtin = build_builtin_tool_schemas()
    names = [tool.name for tool in builtin]
    assert len(names) == len(set(names))
    assert len(builtin) == 480

    rc_names = {tool.name for tool in CONTAINED_RC_TOOLS}
    assert rc_names == ROADCREATOR_TOOL_NAMES
    assert len(CONTAINED_RC_TOOLS) == 40
    assert {name for name in names if name.startswith("rc_")} == rc_names

    speckle_names = {tool.name for tool in SPECKLE_TOOLS}
    assert speckle_names == PHASE2B2A_SPECKLE_TOOL_NAMES
    assert len(SPECKLE_TOOLS) == 11


@pytest.mark.asyncio
async def test_all_tool_schemas_aggregates_builtin_gateways_and_extracted_in_order():
    builtin = build_builtin_tool_schemas()
    raw = await server._all_tool_schemas()

    assert [t.name for t in raw[: len(builtin)]] == [t.name for t in builtin]
    gateway_slice = raw[len(builtin) : len(builtin) + len(MCP_CAPABILITY_GATEWAY_NAMES)]
    assert {t.name for t in gateway_slice} == MCP_CAPABILITY_GATEWAY_NAMES
    assert len({t.name for t in raw}) == len(raw)


@pytest.mark.asyncio
async def test_raw_tool_schemas_are_isolated_across_calls():
    first_builtin = build_builtin_tool_schemas()
    first_builtin[0].inputSchema["properties"]["_injected_test_prop"] = {"type": "string"}

    second_builtin = build_builtin_tool_schemas()
    assert "_injected_test_prop" not in second_builtin[0].inputSchema.get("properties", {})

    first_raw = await server._all_tool_schemas()
    first_raw[0].inputSchema["properties"]["_injected_raw_prop"] = {"type": "string"}

    second_raw = await server._all_tool_schemas()
    assert "_injected_raw_prop" not in second_raw[0].inputSchema.get("properties", {})
