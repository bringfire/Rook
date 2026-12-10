"""Strangler Fig MCP handler registrations for GH2 Knowledge & Learning tools."""

from __future__ import annotations

from typing import Any

from ..dispatch_registry import DispatchContext, register_handler
from ..gh2_knowledge.service import (
    handle_knowledge_index,
    handle_knowledge_query,
    handle_record_learning,
)


@register_handler("gh2_knowledge_query")
async def _handle_gh2_knowledge_query(arguments: dict[str, Any], ctx: DispatchContext) -> dict[str, Any]:
    return await handle_knowledge_query(arguments, ctx)


@register_handler("gh2_knowledge_index")
async def _handle_gh2_knowledge_index(arguments: dict[str, Any], ctx: DispatchContext) -> dict[str, Any]:
    return await handle_knowledge_index(arguments, ctx)


@register_handler("gh2_record_learning")
async def _handle_gh2_record_learning(arguments: dict[str, Any], ctx: DispatchContext) -> dict[str, Any]:
    return await handle_record_learning(arguments, ctx)
