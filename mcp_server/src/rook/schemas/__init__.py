"""Domain-split built-in MCP tool schemas aggregated in canonical order."""

from __future__ import annotations

from mcp.types import Tool

from .contained_rc import RC_TOOLS_PART1, RC_TOOLS_PART2
from .gh import GH2_TOOLS, GH_CORE_TOOLS, GH_DISCOVERY_TOOLS
from .rhino_core import RHINO_INSTANCES_TOOLS, RHINO_SESSION_CORE_TOOLS
from .rhino_geometry import RHINO_GEOMETRY_CORE_TOOLS
from .rhino_learning_and_session import RHINO_GUMBALL_TOOLS, RHINO_LEARNING_TOOLS
from .rhino_scene_and_blocks import RHINO_BLOCKS_AND_OPS_TOOLS
from .rhino_uv_and_export import RHINO_UV_AND_EXPORT_TOOLS
from .rhino_vision import VISION_CAPTURE_AND_3D_TOOLS, VISION_GENERATION_TOOLS
from .reconcile import RECONCILE_TOOLS
from .rookbim import ROOKBIM_TOOLS
from .rookcad import ROOKCAD_TOOLS
from .scene import SCENE_TOOLS
from .speckle import SPECKLE_TOOLS
from .session_agent_meta import (
    AGENT_TOOLS,
    KNOWLEDGE_PARSE_TOOLS,
    METRICS_TOOLS,
    OPENROUTER_TOOLS,
    ROAD_INTERSECTION_TOOLS,
    SCRIPT_LIBRARY_TOOLS,
    SESSION_TOOLS,
)


_BUILTIN_TOOL_SCHEMAS: tuple[Tool, ...] = (
    *RHINO_INSTANCES_TOOLS,
    *OPENROUTER_TOOLS,
    *RHINO_SESSION_CORE_TOOLS,
    *SCRIPT_LIBRARY_TOOLS,
    *RHINO_GEOMETRY_CORE_TOOLS,
    *RHINO_BLOCKS_AND_OPS_TOOLS,
    *KNOWLEDGE_PARSE_TOOLS,
    *RHINO_LEARNING_TOOLS,
    *SESSION_TOOLS,
    *RHINO_GUMBALL_TOOLS,
    *GH_CORE_TOOLS,
    *METRICS_TOOLS,
    *GH_DISCOVERY_TOOLS,
    *RHINO_UV_AND_EXPORT_TOOLS,
    *AGENT_TOOLS,
    *SCENE_TOOLS,
    *RC_TOOLS_PART1,
    *ROAD_INTERSECTION_TOOLS,
    *RC_TOOLS_PART2,
    *VISION_CAPTURE_AND_3D_TOOLS,
    *ROOKBIM_TOOLS,
    *ROOKCAD_TOOLS,
    *VISION_GENERATION_TOOLS,
    *GH2_TOOLS,
    *SPECKLE_TOOLS,
    *RECONCILE_TOOLS,
)


def build_builtin_tool_schemas() -> list[Tool]:
    """Return independent copies of the built-in MCP Tool catalog in canonical order."""
    return [tool.model_copy(deep=True) for tool in _BUILTIN_TOOL_SCHEMAS]
