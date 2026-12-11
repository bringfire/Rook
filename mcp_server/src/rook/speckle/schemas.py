"""Re-export canonical Speckle MCP tool schemas from `rook.schemas.speckle`."""

from __future__ import annotations

from mcp.types import Tool

from rook.schemas.speckle import (
    PHASE1_SPECKLE_TOOL_NAMES,
    PHASE2A_SPECKLE_TOOL_NAMES,
    PHASE2B2A_SPECKLE_TOOL_NAMES,
    SPECKLE_TOOLS,
)


def get_phase1_speckle_schemas() -> list[Tool]:
    """Return the 8 Phase 1 read-only, host-independent Speckle Tool definitions."""
    return [t for t in SPECKLE_TOOLS if t.name in PHASE1_SPECKLE_TOOL_NAMES]


def get_phase2a_speckle_schemas() -> list[Tool]:
    """Return all 10 Phase 1 + 2A Speckle Tool definitions."""
    return [t for t in SPECKLE_TOOLS if t.name in PHASE2A_SPECKLE_TOOL_NAMES]


def get_phase2b2a_speckle_schemas() -> list[Tool]:
    """Return all 11 Phase 1 + 2A + 2B-2a Speckle Tool definitions."""
    return [t for t in SPECKLE_TOOLS if t.name in PHASE2B2A_SPECKLE_TOOL_NAMES]


__all__ = [
    "PHASE1_SPECKLE_TOOL_NAMES",
    "PHASE2A_SPECKLE_TOOL_NAMES",
    "PHASE2B2A_SPECKLE_TOOL_NAMES",
    "SPECKLE_TOOLS",
    "get_phase1_speckle_schemas",
    "get_phase2a_speckle_schemas",
    "get_phase2b2a_speckle_schemas",
]
