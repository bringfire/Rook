"""Re-export canonical Speckle MCP tool schemas from `rook.schemas.speckle`."""

from __future__ import annotations

from mcp.types import Tool

from rook.schemas.speckle import PHASE1_SPECKLE_TOOL_NAMES, SPECKLE_TOOLS


def get_phase1_speckle_schemas() -> list[Tool]:
    """Return the 8 Phase 1 read-only, host-independent Speckle Tool definitions."""
    return list(SPECKLE_TOOLS)


__all__ = [
    "PHASE1_SPECKLE_TOOL_NAMES",
    "SPECKLE_TOOLS",
    "get_phase1_speckle_schemas",
]
