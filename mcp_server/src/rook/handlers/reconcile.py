"""Extracted MCP tool handlers for Rook 2.0 Pillar 3 intake & reconciliation."""

from __future__ import annotations

import os
from typing import Any

from ..decisions import redact_secrets
from ..dispatch_registry import DispatchContext, register_handlers
from ..mcp_tool_profiles import Profile, resolve_profile
from ..reconcile.intake import run_classify_and_tag
from ..reconcile.live_bridge import CallRhinoAsync, LiveBridgeError
from ..reconcile.workflow import run_reconcile_changes
from ..speckle.accounts import AccountResolutionError
from ..speckle.client import SpeckleClientError
from ..speckle.paths import SpecklePathError


def _scoped_call_rhino(ctx: DispatchContext) -> CallRhinoAsync:
    process_id = (
        ctx.verified_instance.get("processId")
        if isinstance(ctx.verified_instance, dict)
        else None
    )

    async def _call(
        endpoint: str,
        method: str = "GET",
        data: dict[str, Any] | None = None,
        **_extra: Any,
    ) -> dict[str, Any]:
        return await ctx.call_rhino(
            endpoint,
            method=method,
            data=data,
            port=ctx.port,
            process_id=process_id,
            verified_instance=ctx.verified_instance,
        )

    return _call


def _readonly_error(tool_name: str) -> dict[str, Any]:
    return {
        "success": False,
        "data": {
            "errorCode": "tool_profile_blocked",
            "error": f"{tool_name} is denied under ROOK_MCP_TOOL_PROFILE=readonly",
        },
    }


def _safe_error(code: str, message: str, *, details: dict[str, Any] | None = None) -> dict[str, Any]:
    payload: dict[str, Any] = {
        "errorCode": code,
        "error": redact_secrets(message),
    }
    if details:
        for k, v in details.items():
            if k not in ("error", "errorCode"):
                payload[k] = v
    return {"success": False, "data": payload}


async def handle_rook_classify_and_tag(
    arguments: dict[str, Any],
    ctx: DispatchContext,
) -> dict[str, Any]:
    if resolve_profile(os.environ) is Profile.READONLY:
        return _readonly_error("rook_classify_and_tag")
    try:
        return await run_classify_and_tag(_scoped_call_rhino(ctx), arguments or {})
    except LiveBridgeError as exc:
        return _safe_error(exc.code, str(exc), details=exc.details)
    except (SpecklePathError, ValueError) as exc:
        return _safe_error("invalid_input", str(exc))


async def handle_rook_reconcile_changes(
    arguments: dict[str, Any],
    ctx: DispatchContext,
) -> dict[str, Any]:
    if resolve_profile(os.environ) is Profile.READONLY:
        return _readonly_error("rook_reconcile_changes")
    try:
        return await run_reconcile_changes(_scoped_call_rhino(ctx), arguments or {})
    except LiveBridgeError as exc:
        return _safe_error(exc.code, str(exc), details=exc.details)
    except (SpeckleClientError, SpecklePathError, AccountResolutionError, ValueError) as exc:
        return _safe_error(getattr(exc, "code", "invalid_input"), str(exc))


register_handlers(
    {
        "rook_classify_and_tag": handle_rook_classify_and_tag,
        "rook_reconcile_changes": handle_rook_reconcile_changes,
    }
)
