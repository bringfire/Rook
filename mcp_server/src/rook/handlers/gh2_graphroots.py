"""Strangler Fig MCP handler registrations for GH2 GraphRoots & Provenance tools."""

from __future__ import annotations

from typing import Any

from ..dispatch_registry import DispatchContext, register_handler
from ..gh2_graphroots.service import (
    handle_graphroots_push,
    handle_graphroots_snapshot,
    handle_provenance,
)


@register_handler("gh2_graphroots_snapshot")
async def _handle_gh2_graphroots_snapshot(arguments: dict[str, Any], ctx: DispatchContext) -> dict[str, Any]:
    return await handle_graphroots_snapshot(arguments, ctx)


@register_handler("gh2_graphroots_push")
async def _handle_gh2_graphroots_push(arguments: dict[str, Any], ctx: DispatchContext) -> dict[str, Any]:
    return await handle_graphroots_push(arguments, ctx)


@register_handler("gh2_provenance")
async def _handle_gh2_provenance(arguments: dict[str, Any], ctx: DispatchContext) -> dict[str, Any]:
    return await handle_provenance(arguments, ctx)
