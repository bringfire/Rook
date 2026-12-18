"""Extracted MCP tool handlers for Rook 2.0 Pillar 3 intake & reconciliation."""

from __future__ import annotations

import os
from typing import Any

from ..decisions import redact_secrets
from ..dispatch_registry import DispatchContext, register_handlers
from ..mcp_tool_profiles import Profile, resolve_profile
from ..reconcile.intake import run_classify_and_tag
from ..reconcile.live_bridge import CallRhinoAsync, LiveBridgeError
from ..reconcile.review import run_reconcile_review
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
    msg = "This write action is blocked while Rook is in read-only mode."
    return {
        "success": False,
        "data": {
            "errorCode": "tool_profile_blocked",
            "error": msg,
            "message": msg,
            "nextAction": "Switch to a writable tool profile before running classification or reconciliation changes.",
        },
    }


def _safe_user_error_text(exc: BaseException) -> str:
    if isinstance(exc, SpecklePathError):
        raw = str(exc)
        if "escapes storage root" in raw:
            return "The requested file or bundle path points outside the allowed Speckle storage folder."
        if "symlink or reparse point" in raw:
            return "The selected Speckle folder uses an unsupported link or junction."
        return "The requested file path is not allowed under the active project or Speckle storage root."
    return redact_secrets(str(exc))


def _safe_user_next_action(exc: BaseException) -> str | None:
    if isinstance(exc, SpecklePathError):
        return "Choose a Speckle bundle inside Rook's Speckle storage folder or re-download the model version, then retry."
    return None


def _safe_error(
    code: str,
    message: str,
    *,
    details: dict[str, Any] | None = None,
    next_action: str | None = None,
) -> dict[str, Any]:
    clean_msg = redact_secrets(message)
    payload: dict[str, Any] = {
        "errorCode": code,
        "error": clean_msg,
        "message": clean_msg,
    }
    if next_action:
        payload["nextAction"] = next_action
    if details:
        for k, v in details.items():
            if k not in ("error", "errorCode", "message"):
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
        return _safe_error(
            "invalid_input",
            _safe_user_error_text(exc),
            next_action=_safe_user_next_action(exc),
        )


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
        return _safe_error(
            getattr(exc, "code", "invalid_input"),
            _safe_user_error_text(exc),
            next_action=_safe_user_next_action(exc),
        )


async def handle_rook_reconcile_review(
    arguments: dict[str, Any],
    ctx: DispatchContext,
) -> dict[str, Any]:
    if resolve_profile(os.environ) is Profile.READONLY:
        return _readonly_error("rook_reconcile_review")
    try:
        return await run_reconcile_review(_scoped_call_rhino(ctx), arguments or {})
    except LiveBridgeError as exc:
        return _safe_error(exc.code, str(exc), details=exc.details)
    except (SpeckleClientError, SpecklePathError, AccountResolutionError, ValueError) as exc:
        return _safe_error(
            getattr(exc, "code", "invalid_input"),
            _safe_user_error_text(exc),
            next_action=_safe_user_next_action(exc),
        )


register_handlers(
    {
        "rook_classify_and_tag": handle_rook_classify_and_tag,
        "rook_reconcile_changes": handle_rook_reconcile_changes,
        "rook_reconcile_review": handle_rook_reconcile_review,
    }
)
