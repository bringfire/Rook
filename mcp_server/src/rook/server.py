"""
Rook MCP Server

Provides MCP tools for Claude to interact with Rhino 3D via the Rook HTTP bridge.
Supports multiple Rhino instances through automatic discovery.
"""

import ast
import asyncio
import copy
import inspect
import json
import logging
import os
import tempfile
import textwrap
import uuid
from collections.abc import Mapping
from contextlib import nullcontext
from contextvars import ContextVar
from pathlib import Path
from typing import Any

import httpx
from mcp.server import Server
from mcp.server.stdio import stdio_server
from mcp import types as mcp_types
from mcp.types import Tool, TextContent

from .gh_authoring_contract import (
    GH_SCRIPT_LANGUAGE_CONFIGS as _GH_SCRIPT_LANGUAGE_CONFIGS,
    model_facing_script_handoff,
    resolved_script_handoff,
)
from .gh_edit_contract import (
    GH_EDIT_TEMP_ID_PATTERN,
    admit_gh_edit_request,
    apply_gh_edit_contract,
)
from .grasshopper_component_contract import (
    is_canonical_lower_guid as _is_canonical_lower_guid,
    project_gh_library_result as _project_gh_library_result,
    valid_component_candidate as _valid_gh_component_candidate,
)
from .mcp_capability_gateway_contract import (
    MCP_CAPABILITY_GATEWAY_NAMES,
    build_mcp_capability_gateway_tools,
)
from .gh_csharp_preflight import (
    is_recognized_csharp_full_source,
    preflight_csharp_script,
)
from .gh_script_receipts import build_script_receipt
from .gh_status_contract import normalize_gh_status_result
from .runtime_paths import (
    load_runtime_dotenv,
    resolve_readable_knowledge_path,
    resolve_runtime_paths,
    resolve_writable_knowledge_path,
)

# Resolve runtime roots and load .env before local modules import environment-dependent code.
RUNTIME_PATHS = resolve_runtime_paths()
LOADED_ENV_PATH = load_runtime_dotenv(RUNTIME_PATHS)

_log_level = getattr(logging, os.environ.get("ROOK_LOG_LEVEL", "INFO").upper(), logging.INFO)
logging.basicConfig(level=_log_level)
logger = logging.getLogger("rook")

# Origin of the in-flight tool dispatch: "native" for a direct MCP call_tool, "meta" while a
# rook_tools_call re-entry is executing its target. Read by _record_observation for telemetry.
_dispatch_origin: ContextVar[str] = ContextVar("_dispatch_origin", default="native")

if logger.isEnabledFor(logging.DEBUG):
    logger.debug(
        "Resolved runtime roots: mode=%s install_root=%s data_root=%s logs_root=%s mcp_server_dir=%s loaded_env=%s",
        RUNTIME_PATHS.mode,
        RUNTIME_PATHS.install_root,
        RUNTIME_PATHS.data_root,
        RUNTIME_PATHS.logs_root,
        RUNTIME_PATHS.mcp_server_dir,
        LOADED_ENV_PATH or "<none>",
    )

from .bridge import (
    native_client,
    DISCOVERY_FOLDER,
    TIMEOUT,
    call_rhino as _bridge_call_rhino,
    discover_instances,
    get_rhino_host,
    get_session_capabilities,
    list_sessions_result,
    rhino_request_context,
)
from .dispatch_registry import (
    EXTRACTED_SCHEMA_PROVIDERS,
    DispatchContext,
    SKIP_POST_TAIL_KEY,
    TAIL_EFFECTIVE_NAME_KEY,
    TOOL_HANDLERS,
    collect_extracted_schemas,
    registry_revision,
)
from .handlers import reconcile as _reconcile_handlers
from .handlers import speckle as _speckle_handlers
from .gh_document_custody import (
    GhDispatchContext,
    GhDocumentCustodyError,
    GhToolClassification,
    apply_gh_dispatch_to_http_data,
    begin_gh_write,
    augment_gh_input_schema,
    clear_observed_gh_document_id,
    current_gh_dispatch_context,
    finish_gh_write,
    gh_dispatch_scope,
    is_canonical_gh_document_id,
    observe_gh_document_id,
    prepare_public_gh_dispatch,
    project_current_gh_document_id,
    refuse_changed_gh_document,
    shorten_gh_refusal,
    validate_public_gh_dispatch,
)
from .mcp_tool_profiles import (
    InvalidProfileError,
    Profile,
    filter_tools,
    profile_blocked_envelope,
    resolve_profile,
    tool_blocked,
)
from .mcp_bridge_routes import MCP_BRIDGE_ROUTES, dispatch_mcp_bridge_route
from .tool_lifecycle import (
    DEPRECATED_INTERACTIVE_COMMAND_TOOLS as _DEPRECATED_INTERACTIVE_COMMAND_TOOLS,
    RHINOSCRIPTSYNTAX_INTERACTIVE_CALLS as _RHINOSCRIPTSYNTAX_INTERACTIVE_CALLS,
    resolve_contained_tool,
)
from .tool_lifecycle_runtime import DispatchOrigin, deny_if_contained
from .capability_index import build_index, validate_arguments
from . import artifacts, handlers as _handlers, merge_execution, script_library, targeting, workbench, work_units
from .mesh2splat import pipeline as mesh2splat_pipeline
targeting.initialize_from_environment()
from .knowledge import query_knowledge, query_knowledge_tiered, record_knowledge, invalidate_condensed_command_cache
from .learning.command_observer import (
    CommandObserver, ObservationStore, DEFAULT_OBSERVATION_STORE_PATH
)
# DSPy, MABWiser (numpy/pandas/scikit-learn) and the command learner are imported
# on first use, never at module import: a cold import of that stack takes tens of
# seconds on a fresh machine and Prime's MCP client gives this server 20 s to answer
# `initialize`. The names below stay module attributes so tests can patch them.


def configure_dspy(*args, **kwargs):
    from .learning.dspy_config import configure_dspy as _configure_dspy
    return _configure_dspy(*args, **kwargs)


def is_configured() -> bool:
    from .learning.dspy_config import is_configured as _is_configured
    return _is_configured()
from .learning.sugiyama import SugiyamaLayout
from .learning.canvas_layout import CanvasLayout, LayoutSettings
from .learning.canvas_align import (
    align_positions,
    canvas_objects_from_payload,
    component_guid as canvas_component_guid,
    connection_inputs_from_payload,
    connection_param_name,
    connection_source_guid,
    connection_sources_from_input,
    distribute_positions,
    straighten_wire_positions,
)
from .learning.phase_tracker import get_phase_tracker
from .learning.knowledge_injector import should_inject, inject_knowledge, record_injection_success
from .learning.unified_store import get_unified_store


async def call_rhino(
    endpoint: str,
    method: str = "GET",
    data: dict | None = None,
    port: int | None = None,
    process_id: int | None = None,
    timeout: httpx.Timeout | float | None = None,
    verified_instance: dict[str, Any] | None = None,
) -> dict[str, Any]:
    """Project service-owned GH custody into bridge requests."""
    context = current_gh_dispatch_context()
    write = begin_gh_write(endpoint, method, data)
    result = await _bridge_call_rhino(
        endpoint,
        method,
        (
            apply_gh_dispatch_to_http_data(endpoint, data)
            if context is not None
            else data
        ),
        port=port,
        process_id=process_id,
        timeout=timeout,
        verified_instance=verified_instance,
    )
    if write is not None:
        finish_gh_write(write, result)
    if context is not None and endpoint.startswith("/gh/"):
        result = observe_gh_document_id(result)
    return result


def _panel_gh_custody_active() -> bool:
    return targeting.get_panel_target_lock() is not None

# DSPy is configured on first use — resolves model from profiles (supports local
# models). Deferred from import time so it never delays the MCP handshake.
_dspy_configured = None  # type: bool | None


def _configure_dspy_if_available() -> bool:
    """Configure DSPy from model profiles once (delegates to the learning boundary
    in rook.learning.dspy_config, which every LM-running module also crosses at
    import). Supports both cloud and local models."""
    global _dspy_configured
    from .learning.dspy_config import ensure_configured
    _dspy_configured = ensure_configured()
    return _dspy_configured

# NOTE: TIMEOUT, DISCOVERY_FOLDER, call_rhino, get_rhino_host,
# and discover_instances are imported from .bridge module above.

READINESS_TRANSPORT_GRACE_SECONDS = 5.0

# Command observation store for learning
observation_store = ObservationStore(DEFAULT_OBSERVATION_STORE_PATH)


class _LazyCommandLearner:
    """Stand-in for the CommandLearner, which is constructed on first use.

    The learner's module and constructor import DSPy and MABWiser. Command
    preflight and knowledge lookups only need the (cheap) knowledge store, which
    this proxy serves without building the learner; learning operations build it
    on demand with the same store instances so state stays consistent.
    """

    def __init__(self, observation_store):
        self._observation_store = observation_store
        self._knowledge_store = _LazyCommandLearner._UNSET
        self._learner = None

    _OWN_FIELDS = frozenset({"_observation_store", "_knowledge_store", "_learner"})
    _UNSET = object()  # distinct from None, which tests assign deliberately

    @property
    def observation_store(self):
        if self._learner is not None:
            return self._learner.observation_store
        return self._observation_store

    @observation_store.setter
    def observation_store(self, value):
        self._observation_store = value
        if self._learner is not None:
            self._learner.observation_store = value

    @property
    def knowledge_store(self):
        if self._learner is not None:
            return self._learner.knowledge_store
        if self._knowledge_store is _LazyCommandLearner._UNSET:
            from .learning.command_knowledge_store import CommandKnowledgeStore
            self._knowledge_store = CommandKnowledgeStore()
        return self._knowledge_store

    @knowledge_store.setter
    def knowledge_store(self, value):
        # Tests replace the store (or set it to None); honour that without
        # building the learner, and mirror it into the learner if it exists.
        self._knowledge_store = value
        if self._learner is not None:
            self._learner.knowledge_store = value

    def _real(self):
        if self._learner is None:
            # Importing the learner crosses the learning boundary (DSPy is
            # configured once at that import); nothing else to do here.
            from .learning.command_learner import CommandLearner
            self._learner = CommandLearner(
                observation_store=self._observation_store,
                knowledge_store=self.knowledge_store,
            )
        return self._learner

    def __getattr__(self, name):
        return getattr(self._real(), name)

    def __setattr__(self, name, value):
        if name in _LazyCommandLearner._OWN_FIELDS or name in ("observation_store", "knowledge_store"):
            object.__setattr__(self, name, value)
        else:
            setattr(self._real(), name, value)


# Command learner with DSPy/MAB integration (built on the first learning operation)
command_learner = _LazyCommandLearner(observation_store)

# Failure tracking for correction detection
# Maps command -> {"inputs": [...], "error": "...", "timestamp": ...}
from datetime import datetime, timedelta, timezone
_recent_failures: dict[str, dict] = {}
_FAILURE_EXPIRY_MINUTES = 30  # Failures older than this are ignored


def _merge_issue_lists(*issue_lists: Any) -> list[str]:
    merged: list[str] = []
    for issues in issue_lists:
        if not isinstance(issues, list):
            continue
        for issue in issues:
            if isinstance(issue, str) and issue not in merged:
                merged.append(issue)
    return merged


def _extract_gh_edit_partial_issues(result: dict[str, Any]) -> tuple[list[str], list[str]]:
    """Extract nested gh_edit warnings/errors without changing top-level success."""
    data = result.get("data")
    if not isinstance(data, dict):
        return ([], [])

    edit_summary = data.get("edit_summary")
    if not isinstance(edit_summary, dict):
        return ([], [])

    errors = _merge_issue_lists(edit_summary.get("errors"))
    warnings = _merge_issue_lists(edit_summary.get("warnings"))
    return (errors, warnings)


def _has_partial_or_unverified_result(result: dict[str, Any]) -> bool:
    """Return true when a result is not a clean knowledge-learning success."""
    data = result.get("data")
    data_partial = isinstance(data, dict) and data.get("partial_success") is True
    data_unverified = isinstance(data, dict) and data.get("verified") is False
    return (
        result.get("partial_success") is True
        or data_partial
        or result.get("verified") is False
        or data_unverified
    )


def _prepare_batch_gh_edit_result(
    edit_result: dict[str, Any],
    temp_id_map: list[tuple[dict[str, Any], str, float, float]],
) -> tuple[dict[str, Any], bool, list[dict[str, Any]], list[str]]:
    """Apply the gh_edit contract and decide whether sequential fallback is safe."""
    contracted = apply_gh_edit_contract(edit_result, strict_partial_success=True)
    data = contracted.get("data")
    edit_summary = data.get("edit_summary", {}) if isinstance(data, dict) else {}
    edit_summary = edit_summary if isinstance(edit_summary, dict) else {}

    partial_success = contracted.get("partial_success") is True or (
        isinstance(data, dict) and data.get("partial_success") is True
    )
    if not contracted.get("success") and not partial_success:
        return contracted, True, [], []

    guid_map = edit_summary.get("instance_guids", {}) or {}
    if not isinstance(guid_map, dict):
        guid_map = {}

    created = []
    use_guid_map = len(guid_map) > 0
    for i, (comp, name, x, y) in enumerate(temp_id_map):
        tid = f"T{i + 1}"
        if use_guid_map and tid not in guid_map:
            continue
        created.append({
            "name": name,
            "component_guid": comp.get("guid", ""),
            "instance_guid": guid_map.get(tid),
            "x": x,
            "y": y,
        })

    errors = _merge_issue_lists(
        contracted.get("errors"),
        data.get("errors") if isinstance(data, dict) else None,
        edit_summary.get("errors"),
    )
    return contracted, False, created, errors


def _find_blocking_rhinoscriptsyntax_call(code: str) -> tuple[str, int] | None:
    """Return the first obvious blocking rhinoscriptsyntax input call, if any."""
    try:
        tree = ast.parse(code, mode="exec")
    except SyntaxError:
        return None

    rs_aliases: set[str] = set()
    imported_names: dict[str, str] = {}
    has_star_import = False

    for node in ast.walk(tree):
        if isinstance(node, ast.Import):
            for alias in node.names:
                if alias.name == "rhinoscriptsyntax":
                    rs_aliases.add(alias.asname or alias.name)
        elif isinstance(node, ast.ImportFrom) and node.module == "rhinoscriptsyntax":
            for alias in node.names:
                if alias.name == "*":
                    has_star_import = True
                    continue
                imported_names[alias.asname or alias.name] = alias.name

    for node in ast.walk(tree):
        if not isinstance(node, ast.Call):
            continue

        func = node.func
        if isinstance(func, ast.Attribute) and isinstance(func.value, ast.Name):
            if func.value.id in rs_aliases and func.attr in _RHINOSCRIPTSYNTAX_INTERACTIVE_CALLS:
                return f"{func.value.id}.{func.attr}()", getattr(node, "lineno", 1)

        if isinstance(func, ast.Name):
            original_name = imported_names.get(func.id, func.id if has_star_import else "")
            if original_name in _RHINOSCRIPTSYNTAX_INTERACTIVE_CALLS:
                return f"{func.id}()", getattr(node, "lineno", 1)

    return None


def _preflight_rhino_command(command: Any) -> dict[str, Any] | None:
    """Reject obviously malformed Rhino command strings before they hit RunScript."""
    from .preflight import preflight_rhino_command
    return preflight_rhino_command(command, command_learner.knowledge_store)


from .schemas import build_builtin_tool_schemas
from .schemas._common import (
    _GH_SCRIPT_PIN_ARRAY_SCHEMA,
    _GH_SCRIPT_PIN_OBJECT_SCHEMA,
    _GH_SCRIPT_PIN_UPDATE_SCHEMA,
    _GH_SCRIPT_VALID_LANGUAGES,
)
from .schemas.rookbim import _rookbim_export_preset_schema


def _interactive_command_learning_enabled() -> bool:
    if os.getenv("ROOK_MCP_TARGET_MODE") == "panel_locked":
        return False
    return os.getenv("ROOK_ENABLE_INTERACTIVE_COMMAND_LEARNING") == "1"


def _interactive_command_deprecated_result(tool_name: str) -> dict[str, Any]:
    return {
        "success": False,
        "data": {
            "error": "interactive_command_deprecated",
            "tool": tool_name,
            "verified": False,
            "recovery": (
                "Autonomous Rhino prompt driving is disabled. Use typed Rook tools, "
                "a known-safe fully scripted rhino_command, "
                "rhino_command_interactive_prompt to inspect state, or "
                "rhino_command_interactive_cancel to recover."
            ),
        },
    }


def _track_failure(command: str, inputs: list, error: str) -> None:
    """Track a command failure for potential correction detection."""
    _recent_failures[command] = {
        "inputs": inputs,
        "error": error,
        "timestamp": datetime.now(),
    }


def _check_for_correction(command: str, success: bool, objects_created: int) -> dict | None:
    """
    Check if this successful execution corrects a recent failure.
    Returns correction info if detected, None otherwise.
    """
    if not success or objects_created == 0:
        return None

    if command not in _recent_failures:
        return None

    failure = _recent_failures[command]

    # Check if failure is recent enough
    age = datetime.now() - failure["timestamp"]
    if age > timedelta(minutes=_FAILURE_EXPIRY_MINUTES):
        del _recent_failures[command]
        return None

    # This success corrects a recent failure
    correction_info = {
        "failed_inputs": failure["inputs"],
        "error": failure["error"],
    }

    # Clear the failure now that it's been corrected
    del _recent_failures[command]

    return correction_info


def _clear_failure(command: str) -> None:
    """Clear tracked failure for a command (e.g., after successful correction)."""
    _recent_failures.pop(command, None)


# gh_execute_intent correction detection (separate from per-tool tracking)
_gh_intent_failures: dict[str, dict] = {}
_GH_FAILURE_EXPIRY_MINUTES = 30
_recent_gh_failures: dict[str, dict] = {}


def _gh_failure_key(operation: str, context: dict[str, Any]) -> str:
    """Build a stable key for GH operation correction detection."""
    target_guid = context.get("target_guid") or ""
    param = context.get("param") or ""
    if target_guid or param:
        return f"{operation}:{target_guid}:{param}"

    guids = context.get("guids")
    if isinstance(guids, list):
        return f"{operation}:{','.join(str(guid) for guid in guids)}"

    try:
        context_key = json.dumps(context, sort_keys=True, default=str)
    except TypeError:
        context_key = str(context)
    return f"{operation}:{context_key}"


def _track_gh_failure(operation: str, context: dict[str, Any], error: str) -> None:
    """Track a GH operation failure for later success/correction detection."""
    _recent_gh_failures[_gh_failure_key(operation, context)] = {
        "context": dict(context),
        "error": error,
        "timestamp": datetime.now(),
    }


def _check_for_gh_correction(
    operation: str,
    context: dict[str, Any],
    success: bool = True,
) -> dict | None:
    """Return correction info when a recent matching GH failure is followed by success."""
    if not success:
        return None

    key = _gh_failure_key(operation, context)
    failure = _recent_gh_failures.pop(key, None)
    if not failure:
        return None

    age = datetime.now() - failure["timestamp"]
    if age > timedelta(minutes=_GH_FAILURE_EXPIRY_MINUTES):
        return None

    return {
        "failed_context": failure["context"],
        "error": failure["error"],
    }

# Agent system state — tracks running/completed agents for status/abort
_active_agents: dict[str, Any] = {}  # agent_id -> {"agent": ..., "task": asyncio.Task, ...}
_agent_results: dict[str, Any] = {}  # agent_id -> SpawnResult/PlanResult
_MAX_AGENT_HISTORY = 50  # Eviction limit for agent tracking dicts

# Tools that agents must NOT have access to (prevents recursive spawning)
_AGENT_MANAGEMENT_TOOLS = frozenset({
    "spawn_agent", "plan_and_execute", "agent_status", "agent_abort", "agent_answer",
})


def _mcp_contents_to_agent_result(result: Any) -> Any:
    """Convert completed MCP content through the existing agent result boundary."""
    if isinstance(result, list) and result:
        content = result[0]
        text = getattr(content, "text", str(content))
        if text.startswith("Error: "):
            remainder = text[len("Error: "):]
            try:
                parsed = json.loads(remainder)
            except (json.JSONDecodeError, TypeError):
                return {"success": False, "data": remainder}
            return {"success": False, "data": parsed}
        try:
            return json.loads(text)
        except (json.JSONDecodeError, TypeError):
            return {"success": True, "data": text}
    return {"success": True, "data": str(result)}


def _effective_mcp_gateway_profile(tool_access: str, active: Profile) -> Profile:
    """Intersect a fixed internal-agent ceiling with the active MCP profile."""
    if tool_access not in {"full", "readonly"}:
        raise ValueError("tool_access must be 'full' or 'readonly'")
    if tool_access == "readonly" or active is Profile.READONLY:
        return Profile.READONLY
    return active


def build_mcp_capability_gateway_executor(tool_access: str):
    """Build one scope-bound client of the canonical MCP gateway handler."""
    if tool_access not in {"full", "readonly"}:
        raise ValueError("tool_access must be 'full' or 'readonly'")
    fixed_access = tool_access

    async def execute(tool_name: str, arguments: dict[str, Any]) -> Any:
        try:
            if tool_name not in MCP_CAPABILITY_GATEWAY_NAMES:
                raise ValueError(
                    f"Unsupported MCP capability gateway tool: {tool_name}"
                )
            active = resolve_profile(os.environ)
            effective = _effective_mcp_gateway_profile(fixed_access, active)
            contents = await _handle_meta_tool(tool_name, arguments, effective)
            return _mcp_contents_to_agent_result(contents)
        except Exception as exc:
            return {"success": False, "error": str(exc)}

    return execute


async def _mcp_tool_executor(tool_name: str, params: dict) -> Any:
    """Route tool calls through MCP call_tool for agent use.

    This is the canonical tool executor shared by spawn_agent and
    plan_and_execute. It converts MCP TextContent responses back
    to plain dicts that the agent loop expects.

    Failure envelopes: call_tool formats failures as `Error: <str>` or
    `Error: <json>`. When the trailing payload parses as JSON (e.g. the
    PR-3 gh_execute_intent handoff response, which carries structured
    fields like `handoff_required` / `recommended_tool` /
    `recommended_language`), return the parsed dict so agent callers can
    branch on those markers without re-parsing the text. When it doesn't
    parse, return the raw string — same surface as before this change.
    """
    denial = deny_if_contained(tool_name, DispatchOrigin.SERVER_DISPATCH)
    if denial is not None:
        return {"success": False, "data": denial}
    try:
        result = await call_tool(tool_name, params)
        return _mcp_contents_to_agent_result(result)
    except Exception as e:
        return {"success": False, "error": str(e)}


def _cleanup_agent_history() -> None:
    """Evict oldest entries when agent tracking dicts exceed limit."""
    while len(_active_agents) > _MAX_AGENT_HISTORY:
        oldest_id = next(iter(_active_agents))
        del _active_agents[oldest_id]
        _agent_results.pop(oldest_id, None)


def _track_intent_failure(intent: str, components: list, error: str) -> None:
    """Track a gh_execute_intent failure for correction detection."""
    key = intent.lower().strip()
    _gh_intent_failures[key] = {
        "intent": intent,
        "components": [c.get("name", "") for c in components] if components else [],
        "error": error,
        "timestamp": datetime.now(),
    }


def _check_intent_correction(intent: str, success: bool, created_count: int) -> dict | None:
    """Check if a successful gh_execute_intent corrects a recent failure."""
    if not success or created_count == 0:
        return None

    key = intent.lower().strip()
    failure = _gh_intent_failures.pop(key, None)
    if failure is None:
        return None

    age = datetime.now() - failure["timestamp"]
    if age > timedelta(minutes=_GH_FAILURE_EXPIRY_MINUTES):
        return None  # Expired, already popped

    return {
        "original_intent": failure["intent"],
        "failed_components": failure["components"],
        "error": failure["error"],
    }


# =============================================================================
# Session Recording Helper
# Records GH tool calls to session history for Path 2 meta-learning
# =============================================================================

async def _record_gh_to_session(
    action: str,
    params: dict,
    result: dict,
    port: int,
    *,
    components_created: list[str] | None = None,
    components_affected: list[str] | None = None,
    components_deleted: list[str] | None = None,
    connections_made: list[tuple] | None = None,
    connections_removed: list[tuple] | None = None,
    patterns_applied: list[str] | None = None,
) -> int | None:
    """Record a GH tool call to session history.

    This is called after GH tool execution to log the action for later
    pattern extraction and reflection.

    Args:
        action: Tool name (e.g., 'gh_edit')
        params: Tool parameters
        result: Raw result from the tool
        port: Rhino port (for document context)
        components_created: GUIDs of created components
        components_affected: GUIDs of modified components
        components_deleted: GUIDs of deleted components
        connections_made: List of (source, source_param, target, target_param)
        connections_removed: List of removed connections
        patterns_applied: Pattern IDs that were used in this action (Phase 2)

    Returns:
        Entry ID if recorded, None if skipped
    """
    try:
        from rook.learning.gh_session_history import get_session_recorder, GHToolResult

        # Get document context from GH
        doc_result = await call_rhino("/gh/document", "GET", port=port)
        if doc_result.get("success") and doc_result.get("data"):
            data = doc_result["data"]
            # Handle both capitalized (C#) and lowercase keys
            document = data.get("Name") or data.get("name") or "unknown.gh"
            document_path = data.get("Path") or data.get("path") or ""
        else:
            document = "unknown.gh"
            document_path = ""

        # Determine outcome from result
        success = result.get("success", False)
        data = result.get("data")
        if isinstance(data, dict):
            success = data.get("success", success)

        errors = _merge_issue_lists(result.get("errors"))
        warnings = _merge_issue_lists(result.get("warnings"))

        if isinstance(data, dict):
            errors = _merge_issue_lists(errors, data.get("errors"))
            warnings = _merge_issue_lists(warnings, data.get("warnings"))
            edit_errors, edit_warnings = _extract_gh_edit_partial_issues(result)
            errors = _merge_issue_lists(errors, edit_errors)
            warnings = _merge_issue_lists(warnings, edit_warnings)
        elif not success:
            error_msg = data if isinstance(data, str) else None
            if error_msg:
                errors = _merge_issue_lists(errors, [error_msg])

        partial_success = result.get("partial_success") is True or (
            isinstance(data, dict) and data.get("partial_success") is True
        )
        partial_metadata = {}
        for key in ("partial_success", "verified", "verification_note"):
            if key in result:
                partial_metadata[key] = result[key]
            elif isinstance(data, dict) and key in data:
                partial_metadata[key] = data[key]

        # Determine outcome level
        if partial_success:
            outcome = "partial"
        elif success and not errors and not warnings:
            outcome = "success"
        elif success:
            outcome = "partial"
        else:
            outcome = "failure"

        # Create GHToolResult
        tool_result = GHToolResult(
            success=success,
            outcome=outcome,
            data=partial_metadata,
            components_created=components_created or [],
            components_affected=components_affected or [],
            components_deleted=components_deleted or [],
            connections_made=connections_made or [],
            connections_removed=connections_removed or [],
            errors=errors,
            warnings=warnings,
        )

        # Record to session
        recorder = get_session_recorder()
        entry_id = await recorder.record(
            action=action,
            params=params,
            result=tool_result,
            document=document,
            document_path=document_path,
            patterns_applied=patterns_applied,
        )

        return entry_id

    except Exception as e:
        logger.warning(f"Failed to record {action} to session: {e}")
        return None

_GH_SCRIPT_PIN_ACCESS_ALIASES = {
    "item": "item",
    "single": "item",
    "list": "list",
    "tree": "tree",
}


def _normalize_gh_script_pin_access(value: Any) -> str:
    access = str(value or "").strip().lower()
    normalized = _GH_SCRIPT_PIN_ACCESS_ALIASES.get(access)
    if not normalized:
        raise ValueError(f"Invalid pin access '{value}'. Expected one of item, list, tree.")
    return normalized


def _normalize_gh_script_pin(
    pin: Any,
    *,
    default_optional: bool | None = None,
) -> dict[str, Any]:
    if isinstance(pin, str):
        parts = pin.split(":", 1)
        raw: dict[str, Any] = {
            "name": parts[0].strip(),
            "type": parts[1].strip() if len(parts) > 1 and parts[1].strip() else "string",
        }
    elif isinstance(pin, dict):
        raw = dict(pin)
    else:
        raise ValueError(f"Unsupported pin definition type: {type(pin).__name__}")

    name = str(raw.get("name") or "").strip()
    if not name:
        raise ValueError("Pin definition is missing a non-empty 'name'")

    normalized: dict[str, Any] = {"name": name}

    pin_type = raw.get("type")
    if pin_type is not None and str(pin_type).strip():
        normalized["type"] = str(pin_type).strip()

    nick = raw.get("nick")
    if nick is not None and str(nick).strip():
        normalized["nick"] = str(nick).strip()

    if "access" in raw and raw.get("access") is not None:
        normalized["access"] = _normalize_gh_script_pin_access(raw["access"])

    if "optional" in raw and raw.get("optional") is not None:
        normalized["optional"] = bool(raw["optional"])
    elif default_optional is not None:
        normalized["optional"] = default_optional

    description = raw.get("description")
    if description is not None and str(description).strip():
        normalized["description"] = str(description).strip()

    if "hidden" in raw and raw.get("hidden") is not None:
        normalized["hidden"] = bool(raw["hidden"])

    return normalized


def _normalize_gh_script_pins(
    pins: Any,
    *,
    default_optional: bool | None = None,
) -> list[dict[str, Any]]:
    if pins is None:
        return []
    if not isinstance(pins, list):
        raise ValueError("Pins must be provided as an array")
    return [
        _normalize_gh_script_pin(pin, default_optional=default_optional)
        for pin in pins
    ]


def _gh_script_pin_defs_to_payload(pin_defs: list[dict[str, Any]]) -> list[dict[str, Any]]:
    payload: list[dict[str, Any]] = []
    for pin in pin_defs:
        entry = {"name": pin["name"]}
        # "type" is forward-compat: the C# /gh/script-params handler currently ignores
        # it (RhinoCode script components use generic object params), but future
        # consumers — param subclass selection, Chirp metadata cache, round-trip
        # preservation from /gh/component reads — need it in the payload. See #38.
        for key in ("type", "current_name", "nick", "access", "optional", "description", "hidden"):
            if key in pin:
                entry[key] = pin[key]
        payload.append(entry)
    return payload


def _gh_script_pin_defs_to_signature_strings(pin_defs: list[dict[str, Any]]) -> list[str]:
    result: list[str] = []
    for pin in pin_defs:
        pin_type = str(pin.get("type") or "string").strip() or "string"
        result.append(f"{pin['name']}:{pin_type}")
    return result


def _gh_component_params_to_script_pin_defs(
    params: dict[str, Any] | None,
    *,
    include_print_output: bool = False,
) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
    if not isinstance(params, dict):
        return [], []

    def _convert(items: Any) -> list[dict[str, Any]]:
        converted: list[dict[str, Any]] = []
        if not isinstance(items, list):
            return converted
        for item in items:
            if not isinstance(item, dict):
                continue
            name = item.get("Name") or item.get("name")
            if not isinstance(name, str) or not name.strip():
                continue
            entry: dict[str, Any] = {"name": name.strip()}
            pin_type = item.get("TypeName") or item.get("typeName") or item.get("type")
            if isinstance(pin_type, str) and pin_type.strip():
                entry["type"] = pin_type.strip()
            nick = item.get("NickName") or item.get("nickName") or item.get("nick")
            if isinstance(nick, str) and nick.strip() and nick.strip() != entry["name"]:
                entry["nick"] = nick.strip()
            access = item.get("Access") or item.get("access")
            if isinstance(access, str) and access.strip():
                entry["access"] = access.strip().lower()
            optional = item.get("Optional")
            if optional is None:
                optional = item.get("optional")
            if isinstance(optional, bool):
                entry["optional"] = optional
            description = item.get("Description") or item.get("description")
            if isinstance(description, str) and description.strip():
                entry["description"] = description.strip()
            hidden = item.get("Hidden")
            if hidden is None:
                hidden = item.get("hidden")
            if isinstance(hidden, bool):
                entry["hidden"] = hidden
            converted.append(entry)
        return converted

    inputs = _convert(params.get("Inputs") or params.get("inputs"))
    outputs = _convert(params.get("Outputs") or params.get("outputs"))
    if not include_print_output and outputs:
        outputs = outputs[1:]
    return inputs, outputs


def _merge_gh_script_pin_metadata(
    generated: list[dict[str, Any]],
    requested: list[dict[str, Any]],
) -> list[dict[str, Any]]:
    if not generated or not requested:
        return generated

    merged = [dict(pin) for pin in generated]
    by_name = {
        str(pin.get("name") or "").strip().lower(): pin
        for pin in requested
        if str(pin.get("name") or "").strip()
    }

    for idx, pin in enumerate(merged):
        requested_pin = by_name.get(str(pin.get("name") or "").strip().lower())
        if requested_pin is None and idx < len(requested):
            requested_pin = requested[idx]
        if requested_pin is None:
            continue

        for key in ("type", "nick", "access", "optional", "description", "hidden"):
            if key in requested_pin:
                pin[key] = requested_pin[key]

        merged[idx] = pin

    return merged


def _apply_gh_script_pin_updates(
    pins: list[dict[str, Any]],
    updates: Any,
    *,
    direction: str,
) -> list[dict[str, Any]]:
    if updates is None:
        return pins
    if not isinstance(updates, list):
        raise ValueError(f"{direction} pin updates must be provided as an array")

    updated = [dict(pin) for pin in pins]
    for idx, raw_update in enumerate(updates):
        if not isinstance(raw_update, dict):
            raise ValueError(f"{direction} update at index {idx} must be an object")

        target_index = raw_update.get("index")
        current_name = raw_update.get("current_name")
        resolved_index: int | None = None

        if isinstance(target_index, int):
            if target_index < 0 or target_index >= len(updated):
                raise ValueError(
                    f"{direction} update at index {idx} targets missing pin index {target_index}"
                )
            resolved_index = target_index
        elif isinstance(current_name, str) and current_name.strip():
            current_name_lower = current_name.strip().lower()
            for pin_index, pin in enumerate(updated):
                pin_names = [str(pin.get("name") or "").lower()]
                if "nick" in pin:
                    pin_names.append(str(pin["nick"]).lower())
                if current_name_lower in pin_names:
                    resolved_index = pin_index
                    break
            if resolved_index is None:
                raise ValueError(
                    f"{direction} update at index {idx} targets missing pin '{current_name}'"
                )
        else:
            raise ValueError(
                f"{direction} update at index {idx} must provide either 'index' or 'current_name'"
            )

        pin = dict(updated[resolved_index])
        original_name = str(pin.get("name") or "").strip()
        if original_name and "current_name" not in pin:
            pin["current_name"] = original_name
        for key in ("name", "type", "nick", "description"):
            if key in raw_update and raw_update[key] is not None:
                value = str(raw_update[key]).strip()
                if not value and key == "name":
                    raise ValueError(f"{direction} update at index {idx} has an empty new name")
                if value:
                    pin[key] = value
                elif key in pin:
                    del pin[key]

        if "access" in raw_update and raw_update["access"] is not None:
            pin["access"] = _normalize_gh_script_pin_access(raw_update["access"])
        if "optional" in raw_update and raw_update["optional"] is not None:
            pin["optional"] = bool(raw_update["optional"])
        if "hidden" in raw_update and raw_update["hidden"] is not None:
            pin["hidden"] = bool(raw_update["hidden"])

        updated[resolved_index] = pin

    return updated


def _build_gh_python_preamble(pins_in: list[dict[str, Any]]) -> str:
    """Generate a Python preamble that reads raw GH wrappers via ghenv.VolatileData.

    RhinoCode's Python 3 Generic Data pin automatic conversion strips wrapper
    identity and emits ephemeral runtime Guids for reference params (issue #45).
    Rather than chase those non-doc Guids through RhinoDoc.FindId (which misses),
    this preamble bypasses RhinoCode's conversion and reads directly from
    `ghenv.Component.Params.Input[i].VolatileData` — the authoritative source
    of GH_Curve / GH_Brep / etc. wrappers with intact .Value and .ReferenceID.

    Emits three helpers plus one call per coerceable pin:
      - _gh_extract_one(i, cast)    — item access: first non-empty branch, first Value
      - _gh_extract_list(i, cast)   — list access: flatten all branches into one list
      - _gh_extract_tree(i, cast)   — tree access: preserve original GH paths

    cast is a primitive type (float / int / bool) for numeric pins, None otherwise.
    Pin index `i` is the position in pins_in, which matches IGH_Param order in
    GH_ComponentParamServer.Input after ScriptParams registration.

    Note: after PR #48, `ReferenceID` carries the Rhino doc guid on reference
    params, but this preamble prefers `.Value` — ReferenceID is metadata only.
    """
    # Geometry types that need a Value-based unwrap (all handled uniformly by the
    # ghenv path — no per-type accessor needed since GH_Point.Value → Point3d,
    # GH_Curve.Value → Curve, etc.).
    _DOC_GEOMETRY = {"Point3d", "Curve", "Surface", "Brep", "Mesh"}
    _VALUE_GEOMETRY = {
        "Vector3d", "Plane", "Line", "Circle", "Arc", "Box",
        "Polyline", "Point2d", "Interval", "Rectangle3d", "Transform",
    }
    _NUMERIC_TYPES = {
        "float": "float",
        "double": "float",
        "int": "int",
        "bool": "bool",
    }

    # Plan: (pin_index, var_name, cast_or_None, access). Skip strings and unknowns.
    pin_plan: list[tuple[int, str, str | None, str]] = []
    for idx, pin in enumerate(pins_in):
        name = pin["name"]
        ptype = str(pin.get("type") or "string").strip() or "string"
        access = str(pin.get("access") or "item").strip().lower() or "item"
        if access not in ("item", "list", "tree"):
            access = "item"

        if ptype in _DOC_GEOMETRY or ptype in _VALUE_GEOMETRY:
            pin_plan.append((idx, name, None, access))
        elif ptype in _NUMERIC_TYPES:
            pin_plan.append((idx, name, _NUMERIC_TYPES[ptype], access))
        # string and unknown types pass through unchanged

    if not pin_plan:
        return ""

    needs_tree = any(access == "tree" for _, _, _, access in pin_plan)

    lines = [
        "# ── Auto-generated GH input coercion (do not edit) ──────────",
        "# Reads raw wrappers via ghenv.Component.Params.Input[i].VolatileData,",
        "# bypassing RhinoCode's automatic Generic-Data conversion which would",
        "# otherwise emit ephemeral Guids for reference-param inputs (issue #45).",
        "",
        "def _gh_cast_warn(_i, _cast, _v):",
        '    """Emit one GH runtime warning per cast-failure fallback. Defensive — never raises, never breaks the solve. See issue #50."""',
        "    try:",
        "        import Grasshopper as _gh",
        "        ghenv.Component.AddRuntimeMessage(",
        "            _gh.Kernel.GH_RuntimeMessageLevel.Warning,",
        '            "Pin %d: cast to %s failed for value of type %s; substituted %s(0)" % (_i, _cast.__name__, type(_v).__name__, _cast.__name__)',
        "        )",
        "    except Exception: pass",
        "",
        "def _gh_extract_one(_i, _cast=None):",
        '    """Item access: first non-empty branch, first wrapper .Value. Returns None if empty or out of bounds."""',
        "    _inputs = ghenv.Component.Params.Input",
        "    if _i >= _inputs.Count: return None",
        "    _vd = _inputs[_i].VolatileData",
        "    if _vd.PathCount == 0 or _vd.DataCount == 0: return None",
        "    # Scan every wrapper across every branch; return the first non-None Value.",
        "    # Matches GH's native item-access semantics which skip null wrappers rather",
        "    # than reporting no-data on the first null.",
        "    _warned = False",
        "    for _p, _b in zip(_vd.Paths, _vd.Branches):",
        "        for _w in _b:",
        "            _v = _w.Value if hasattr(_w, 'Value') else _w",
        "            if _v is None: continue",
        "            if _cast is not None:",
        "                try: _v = _cast(_v)",
        "                except Exception:",
        "                    if not _warned: _gh_cast_warn(_i, _cast, _v); _warned = True",
        "                    _v = _cast(0)  # bad-cast falls back to numeric default",
        "            return _v",
        "    return None",
        "",
        "def _gh_extract_list(_i, _cast=None):",
        '    """List access: intentionally flatten ALL branches into one list. Matches GH list-access semantics where tree topology is discarded in favor of a single stream. Cast applied per-item; None items become cast(0) when cast is given, else None."""',
        "    _inputs = ghenv.Component.Params.Input",
        "    if _i >= _inputs.Count: return []",
        "    _vd = _inputs[_i].VolatileData",
        "    _out = []",
        "    _warned = False",
        "    for _p, _b in zip(_vd.Paths, _vd.Branches):",
        "        for _w in _b:",
        "            _v = _w.Value if hasattr(_w, 'Value') else _w",
        "            if _v is None:",
        "                _out.append(None if _cast is None else _cast(0))",
        "                continue",
        "            if _cast is not None:",
        "                try: _v = _cast(_v)",
        "                except Exception:",
        "                    if not _warned: _gh_cast_warn(_i, _cast, _v); _warned = True",
        "                    _v = _cast(0)  # bad-cast falls back to numeric default",
        "            _out.append(_v)",
        "    return _out",
        "",
    ]

    if needs_tree:
        lines.extend([
            "def _gh_extract_tree(_i, _cast=None):",
            '    """Tree access: preserve the original GH_Path objects (not inferred integer indices). Coerce leaves via .Value and optional cast; rebuild DataTree[object]."""',
            "    import Grasshopper as _gh",
            "    _tree = _gh.DataTree[object]()",
            "    _inputs = ghenv.Component.Params.Input",
            "    if _i >= _inputs.Count: return _tree",
            "    _vd = _inputs[_i].VolatileData",
            "    _warned = False",
            "    for _p, _b in zip(_vd.Paths, _vd.Branches):",
            "        _c = []",
            "        for _w in _b:",
            "            _v = _w.Value if hasattr(_w, 'Value') else _w",
            "            if _v is None:",
            "                _c.append(None if _cast is None else _cast(0))",
            "                continue",
            "            if _cast is not None:",
            "                try: _v = _cast(_v)",
            "                except Exception:",
            "                    if not _warned: _gh_cast_warn(_i, _cast, _v); _warned = True",
            "                    _v = _cast(0)  # bad-cast falls back to numeric default",
            "            _c.append(_v)",
            "        _tree.AddRange(_c, _p)",
            "    return _tree",
            "",
        ])

    for idx, name, cast, access in pin_plan:
        cast_arg = f", {cast}" if cast else ""
        if access == "item":
            # For numeric item access, preserve existing behavior: None → cast(0).
            # Non-numeric item with no upstream → None (user can handle explicitly).
            if cast:
                lines.append(f"{name} = _gh_extract_one({idx}{cast_arg})")
                lines.append(f"if {name} is None: {name} = {cast}(0)")
            else:
                lines.append(f"{name} = _gh_extract_one({idx})")
        elif access == "list":
            lines.append(f"{name} = _gh_extract_list({idx}{cast_arg})")
        else:  # tree
            lines.append(f"{name} = _gh_extract_tree({idx}{cast_arg})")

    lines.append("# ── End coercion ─────────────────────────────────────────────")
    lines.append("")

    return "\n".join(lines) + "\n"


def _build_gh_python_output_postamble(pins_out: list[dict[str, Any]]) -> str:
    """Coerce declared Python geometry outputs before RhinoCode stores them.

    RhinoCode can expose Python list items to downstream GH as Python.Runtime
    PyObject wrappers even when the script assigned RhinoCommon values. For
    declared list-access geometry outputs, rebuild the output as a typed .NET
    List[T] while still inside the Python component solve.
    """
    geometry_types = {
        "Point3d": "_rook_rg.Point3d",
        "Vector3d": "_rook_rg.Vector3d",
        "Plane": "_rook_rg.Plane",
        "Line": "_rook_rg.Line",
        "Circle": "_rook_rg.Circle",
        "Arc": "_rook_rg.Arc",
        "Box": "_rook_rg.Box",
        "Polyline": "_rook_rg.Polyline",
        "Point2d": "_rook_rg.Point2d",
        "Interval": "_rook_rg.Interval",
        "Rectangle3d": "_rook_rg.Rectangle3d",
        "Transform": "_rook_rg.Transform",
        "Curve": "_rook_rg.Curve",
        "Surface": "_rook_rg.Surface",
        "Brep": "_rook_rg.Brep",
        "Mesh": "_rook_rg.Mesh",
    }

    output_plan: list[tuple[str, str]] = []
    for pin in pins_out:
        name = str(pin.get("name") or "").strip()
        ptype = str(pin.get("type") or "").strip()
        access = str(pin.get("access") or "item").strip().lower() or "item"
        dotnet_type = geometry_types.get(ptype)
        if name and dotnet_type and access == "list":
            output_plan.append((name, dotnet_type))

    if not output_plan:
        return ""

    lines = [
        "",
        "# ── Auto-generated GH output coercion (do not edit) ─────────",
        "# Rebuild declared geometry list outputs as typed .NET lists so",
        "# downstream GH/Rhino receives RhinoCommon geometry, not PyObject blobs.",
        "import Rhino.Geometry as _rook_rg",
        "from System.Collections.Generic import List as _rook_List",
        "",
        "def _rook_gh_output_list(_value, _type):",
        "    if _value is None:",
        "        return None",
        "    _items = _rook_List[_type]()",
        "    for _item in _value:",
        "        _items.Add(_item)",
        "    return _items",
        "",
    ]

    for name, dotnet_type in output_plan:
        lines.extend([
            "try:",
            f"    {name} = _rook_gh_output_list({name}, {dotnet_type})",
            "except NameError:",
            "    pass",
        ])

    lines.append("# ── End output coercion ─────────────────────────────────────")
    lines.append("")

    return "\n".join(lines) + "\n"


def _build_gh_csharp_wrapper(
    code: str,
    pins_in: list[dict[str, Any]],
    pins_out: list[dict[str, Any]],
) -> str:
    """Wrap user C# code in the GH_ScriptInstance boilerplate required by RhinoCode C# Script.

    If the user already provides a full class (contains 'class Script_Instance' or
    'void RunScript'), the code is returned unchanged. Otherwise, the code is treated
    as the body of RunScript and wrapped automatically.

    IMPORTANT: RhinoCode C# Script components enforce that RunScript parameters use
    the exact pin names and are always typed as `object`. The wrapper cannot rename
    or retype parameters. User code receives `object` inputs and must cast as needed.
    The wrapper does NOT auto-generate casts — the caller (Claude/agent) should write
    code that handles `object` inputs, e.g. `var r = Convert.ToDouble(R);`.
    """
    # Detect full-class code — pass through unchanged
    if is_recognized_csharp_full_source(code):
        return code

    # Build RunScript parameter list — all object, matching RhinoCode's enforced signature
    in_names = [pin["name"] for pin in pins_in]
    out_names = [pin["name"] for pin in pins_out]

    params = []
    for name in in_names:
        params.append(f"object {name}")
    for name in out_names:
        params.append(f"ref object {name}")

    param_str = ", ".join(params)

    # Indent user code
    indented = "\n".join("        " + line if line.strip() else "" for line in code.splitlines())

    return f"""using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Rhino;
using Rhino.Geometry;
using Grasshopper;
using Grasshopper.Kernel;

public class Script_Instance : GH_ScriptInstance
{{
    private void RunScript({param_str})
    {{
{indented}
    }}
}}
"""


def _dict_get_ci(value: Any, key: str, default: Any = None) -> Any:
    if not isinstance(value, dict):
        return default
    if key in value:
        return value[key]
    key_lower = key.lower()
    for existing_key, existing_value in value.items():
        if isinstance(existing_key, str) and existing_key.lower() == key_lower:
            return existing_value
    return default


_GH_UPDATE_SCRIPT_RUNTIMES: dict[str, dict[str, Any]] = {
    "Python3Component": {
        "detected_runtime": "RhinoCode Python 3",
        "detected_language": "python",
        "supports_update": True,
        "legacy": False,
    },
    "GhPythonComponent": {
        "detected_runtime": "GH1 legacy Python",
        "detected_language": "python",
        "supports_update": True,
        "legacy": True,
    },
    "CSharpComponent": {
        "detected_runtime": "RhinoCode C#",
        "detected_language": "csharp",
        "supports_update": True,
        "legacy": False,
    },
    "CSharpScriptComponent": {
        "detected_runtime": "RhinoCode C#",
        "detected_language": "csharp",
        "supports_update": True,
        "legacy": False,
    },
    "Component_CSNET_Script": {
        "detected_runtime": "GH1 legacy C#/.NET Script",
        "detected_language": "csharp",
        "supports_update": False,
        "legacy": True,
    },
}


def _classify_gh_update_script_runtime(
    script_data: Any,
    component_data: Any,
    requested_language: str = "auto",
) -> dict[str, Any]:
    """Classify an existing GH script component from exact /gh/script Type values."""
    component_type = _dict_get_ci(script_data, "Type")
    if not isinstance(component_type, str) or not component_type.strip():
        raise ValueError("Unsupported script component: /gh/script did not return a Type")

    component_type = component_type.strip()
    runtime = _GH_UPDATE_SCRIPT_RUNTIMES.get(component_type)
    if runtime is None:
        raise ValueError(f"Unsupported script component Type for gh_update_script: {component_type}")

    requested = str(requested_language or "auto").strip().lower()
    if requested not in ("auto", "python", "csharp"):
        raise ValueError("Invalid language. Choose 'auto', 'python', or 'csharp'.")
    if requested != "auto" and requested != runtime["detected_language"]:
        raise ValueError(
            f"Requested language '{requested}' does not match detected "
            f"{runtime['detected_language']} runtime ({runtime['detected_runtime']})."
        )

    return {"component_type": component_type, **runtime}


def _prepare_gh_update_script_source(
    *,
    code: Any,
    mode: str,
    runtime: dict[str, Any],
    inputs: list[dict[str, Any]],
    outputs: list[dict[str, Any]],
    python_preamble: bool,
) -> dict[str, Any]:
    if not isinstance(code, str) or not code.strip():
        raise ValueError("Missing required parameter: code")

    selected_mode = str(mode or "auto").strip().lower()
    if selected_mode not in ("auto", "body", "full_source"):
        raise ValueError("Invalid mode. Choose 'auto', 'body', or 'full_source'.")

    component_type = runtime.get("component_type")
    if component_type == "Component_CSNET_Script":
        raise ValueError(
            "GH1 legacy C#/.NET Script cannot be safely updated by gh_update_script. "
            "Use raw gh_set_script as the escape hatch."
        )

    if component_type == "GhPythonComponent":
        return {"source": code, "mode_used": "full_source", "wrapped": False}

    if component_type in ("CSharpComponent", "CSharpScriptComponent"):
        is_full_source = is_recognized_csharp_full_source(code)
        preflight_mode = "full_source" if (
            selected_mode == "full_source" or (selected_mode == "auto" and is_full_source)
        ) else "body"
        preflight = preflight_csharp_script(
            code=code,
            pins_in=inputs,
            pins_out=outputs,
            mode=preflight_mode,
        )
        if not preflight.ok:
            raise ValueError(f"C# script preflight failed: {preflight.message}")
        if selected_mode == "full_source":
            if not is_full_source:
                raise ValueError("C# full_source mode requires Script_Instance or RunScript source")
            return {"source": code, "mode_used": "full_source", "wrapped": False}
        if selected_mode == "auto" and is_full_source:
            return {"source": code, "mode_used": "full_source", "wrapped": False}
        return {
            "source": _build_gh_csharp_wrapper(code, inputs, outputs),
            "mode_used": "body",
            "wrapped": True,
        }

    if component_type == "Python3Component":
        if selected_mode == "full_source":
            return {"source": code, "mode_used": "full_source", "wrapped": False}

        source_parts: list[str] = []
        wrapped = False
        if python_preamble:
            if "# ── Auto-generated GH input coercion" not in code:
                preamble = _build_gh_python_preamble(inputs)
                if preamble:
                    source_parts.append(preamble)
                    wrapped = True
            source_parts.append(code)
            if "# ── Auto-generated GH output coercion" not in code:
                postamble = _build_gh_python_output_postamble(outputs)
                if postamble:
                    source_parts.append(postamble)
                    wrapped = True
            source = "".join(source_parts)
        else:
            source = code
        return {"source": source, "mode_used": "body", "wrapped": wrapped}

    raise ValueError(f"Unsupported script component Type for gh_update_script: {component_type}")


def _gh_update_script_message_count(value: Any) -> int:
    if value is None:
        return 0
    if isinstance(value, list):
        return len(value)
    return 1


def _gh_update_script_messages(value: Any) -> list[Any]:
    if value is None:
        return []
    if isinstance(value, list):
        return value
    return [value]


def _gh_update_script_route_count(value: Any) -> int | None:
    if isinstance(value, bool):
        return None
    if isinstance(value, int):
        return value
    return None


def _empty_gh_update_script_error_summary() -> dict[str, Any]:
    return {
        "component_errors": [],
        "component_warnings": [],
        "canvas_error_count": 0,
        "canvas_warning_count": 0,
        "unrelated_error_count": 0,
        "unrelated_warning_count": 0,
    }


def _looks_like_guid(value: Any) -> bool:
    if not isinstance(value, str) or not value.strip():
        return False
    try:
        uuid.UUID(value.strip())
        return True
    except ValueError:
        return False


def _gh_update_script_candidate_ids(value: Any, keys: tuple[str, ...]) -> list[str]:
    if not isinstance(value, dict):
        return []
    candidates: list[str] = []
    for key in keys:
        candidate = _dict_get_ci(value, key)
        if isinstance(candidate, str) and candidate.strip():
            candidates.append(candidate.strip())
    return candidates


def _gh_update_script_resolved_guid(
    *,
    caller_guid: str,
    component_data: Any,
    script_data: Any,
    write_data: Any,
) -> str:
    caller = str(caller_guid)
    caller_lower = caller.lower()
    instance_keys = ("instanceGuid", "InstanceGuid", "componentGuid", "ComponentGuid")
    generic_keys = ("guid", "Guid", "id", "Id")

    candidates: list[str] = []
    # Component metadata is the authoritative source for live instance identity.
    candidates.extend(_gh_update_script_candidate_ids(component_data, instance_keys))
    candidates.extend(_gh_update_script_candidate_ids(component_data, generic_keys))
    candidates.extend(_gh_update_script_candidate_ids(script_data, instance_keys + generic_keys))
    candidates.extend(_gh_update_script_candidate_ids(write_data, instance_keys + generic_keys))

    for candidate in candidates:
        if candidate.lower() != caller_lower and _looks_like_guid(candidate):
            return candidate
    for candidate in candidates:
        if candidate.lower() != caller_lower:
            return candidate
    return caller


def _is_gh_short_id(value: Any) -> bool:
    if not isinstance(value, str):
        return False
    value = value.strip()
    return len(value) > 1 and value[0].upper() == "C" and value[1:].isdigit()


def _summarize_gh_update_script_errors(errors_response: Any, guid: str) -> dict[str, Any]:
    if isinstance(errors_response, dict) and errors_response.get("success") is False:
        summary = _empty_gh_update_script_error_summary()
        summary["error_check_failed"] = errors_response.get("data", "Unknown /gh/errors failure")
        return summary

    data = errors_response
    if isinstance(errors_response, dict):
        wrapped_data = _dict_get_ci(errors_response, "data")
        if wrapped_data is not None:
            data = wrapped_data
    if not isinstance(data, dict):
        summary = _empty_gh_update_script_error_summary()
        summary["error_check_failed"] = "Invalid /gh/errors response"
        return summary

    errors = _dict_get_ci(data, "errors")
    warnings = _dict_get_ci(data, "warnings")
    if not isinstance(errors, list) or not isinstance(warnings, list):
        summary = _empty_gh_update_script_error_summary()
        summary["error_check_failed"] = "Malformed /gh/errors response"
        return summary

    guid_lower = str(guid).lower()
    component_errors: list[Any] = []
    component_warnings: list[Any] = []
    canvas_error_count = 0
    canvas_warning_count = 0
    unrelated_error_count = 0
    unrelated_warning_count = 0
    target_in_error_bucket = False
    target_in_warning_bucket = False
    seen: set[tuple[str, str, str]] = set()

    def _add_messages(entry_guid: Any, kind: str, messages: Any) -> None:
        nonlocal canvas_error_count, canvas_warning_count
        nonlocal unrelated_error_count, unrelated_warning_count
        for message in _gh_update_script_messages(messages):
            dedupe_key = (str(entry_guid or ""), kind, repr(message))
            if dedupe_key in seen:
                continue
            seen.add(dedupe_key)
            is_component = isinstance(entry_guid, str) and entry_guid.lower() == guid_lower
            if kind == "errors":
                canvas_error_count += 1
                if is_component:
                    component_errors.append(message)
                else:
                    unrelated_error_count += 1
            else:
                canvas_warning_count += 1
                if is_component:
                    component_warnings.append(message)
                else:
                    unrelated_warning_count += 1

    def _entry_messages(entry: Any, primary_kind: str) -> tuple[Any, Any, Any]:
        if not isinstance(entry, dict):
            return None, entry if primary_kind == "errors" else None, entry if primary_kind == "warnings" else None
        entry_guid = _dict_get_ci(entry, "guid")
        error_messages = _dict_get_ci(entry, "errors")
        warning_messages = _dict_get_ci(entry, "warnings")
        if error_messages is None and warning_messages is None:
            fallback = _dict_get_ci(entry, "messages")
            if fallback is None:
                fallback = _dict_get_ci(entry, "message")
            if primary_kind == "errors":
                error_messages = fallback
            else:
                warning_messages = fallback
        return entry_guid, error_messages, warning_messages

    for primary_kind in ("errors", "warnings"):
        entries = errors if primary_kind == "errors" else warnings
        for entry in entries:
            entry_guid, error_messages, warning_messages = _entry_messages(entry, primary_kind)
            is_target_entry = isinstance(entry_guid, str) and entry_guid.lower() == guid_lower
            if is_target_entry and primary_kind == "errors":
                target_in_error_bucket = True
            elif is_target_entry and primary_kind == "warnings":
                target_in_warning_bucket = True
            _add_messages(entry_guid, "errors", error_messages)
            _add_messages(entry_guid, "warnings", warning_messages)

    route_error_count = _gh_update_script_route_count(_dict_get_ci(data, "ErrorCount"))
    route_warning_count = _gh_update_script_route_count(_dict_get_ci(data, "WarningCount"))
    if route_error_count is not None:
        canvas_error_count = route_error_count
        unrelated_error_count = max(
            0,
            route_error_count - (1 if target_in_error_bucket else 0),
        )
    if route_warning_count is not None:
        canvas_warning_count = route_warning_count
        unrelated_warning_count = max(
            0,
            route_warning_count - (1 if target_in_warning_bucket else 0),
        )

    summary = _empty_gh_update_script_error_summary()
    summary.update({
        "component_errors": component_errors,
        "component_warnings": component_warnings,
        "canvas_error_count": canvas_error_count,
        "canvas_warning_count": canvas_warning_count,
        "unrelated_error_count": unrelated_error_count,
        "unrelated_warning_count": unrelated_warning_count,
    })
    return summary


def _gh_update_script_count_from_snapshot(value: Any, fallback: int) -> int:
    if isinstance(value, bool):
        return fallback
    if isinstance(value, int):
        return value
    if isinstance(value, list):
        return len(value)
    return fallback


def _summarize_gh_update_script_snapshot(snapshot_response: Any, short_id: str) -> dict[str, Any]:
    if isinstance(snapshot_response, dict) and snapshot_response.get("success") is False:
        summary = _empty_gh_update_script_error_summary()
        summary["snapshot_check_failed"] = snapshot_response.get("data", "Unknown /gh/snapshot failure")
        return summary

    data = snapshot_response
    if isinstance(snapshot_response, dict):
        wrapped_data = _dict_get_ci(snapshot_response, "data")
        if wrapped_data is not None:
            data = wrapped_data
    if not isinstance(data, dict):
        summary = _empty_gh_update_script_error_summary()
        summary["snapshot_check_failed"] = "Invalid /gh/snapshot response"
        return summary

    components = _dict_get_ci(data, "components", [])
    if not isinstance(components, list):
        components = []

    target = None
    short_id_lower = short_id.lower()
    for component in components:
        if not isinstance(component, dict):
            continue
        component_id = _dict_get_ci(component, "id")
        if isinstance(component_id, str) and component_id.lower() == short_id_lower:
            target = component
            break

    component_errors = _gh_update_script_messages(_dict_get_ci(target, "errors")) if target else []
    component_warnings = _gh_update_script_messages(_dict_get_ci(target, "warnings")) if target else []

    diagnostics = _dict_get_ci(data, "diagnostics", {})
    if not isinstance(diagnostics, dict):
        diagnostics = {}
    canvas_error_count = _gh_update_script_count_from_snapshot(
        _dict_get_ci(diagnostics, "errors"),
        len(component_errors),
    )
    canvas_warning_count = _gh_update_script_count_from_snapshot(
        _dict_get_ci(diagnostics, "warnings"),
        len(component_warnings),
    )

    summary = _empty_gh_update_script_error_summary()
    summary.update({
        "component_errors": component_errors,
        "component_warnings": component_warnings,
        "canvas_error_count": canvas_error_count,
        "canvas_warning_count": canvas_warning_count,
        "unrelated_error_count": max(0, canvas_error_count - len(component_errors)),
        "unrelated_warning_count": max(0, canvas_warning_count - len(component_warnings)),
    })
    if target is None:
        summary["snapshot_check_failed"] = f"Component {short_id} not found in /gh/snapshot"
    return summary


def _gh_update_script_should_defer(write_data: Any) -> tuple[bool, dict[str, Any]]:
    """Read the scheduling contract from the /gh/script write response.

    ``verification_deferred`` describes solve completion at managed callback
    return time.  It does not mean that Grasshopper rejected the schedule.
    The authoritative ``schedule_acceptance`` field therefore decides whether
    the MCP layer can wait briefly and perform its own error verification.
    Legacy responses without that field keep their prior behavior.
    """
    flags: dict[str, Any] = {}
    if isinstance(write_data, dict):
        for key in (
            "schedule_classification",
            "schedule_acceptance",
            "schedule_failure_code",
            "verification_deferred",
            "solver_locked",
            "solver_state_known",
            "solve_scheduled",
        ):
            if key in write_data:
                flags[key] = write_data[key]

    if "schedule_acceptance" in flags:
        acceptance = flags["schedule_acceptance"]
        if isinstance(acceptance, str) and acceptance.strip().lower() == "accepted":
            return False, flags
        return True, flags

    return bool(flags.get("verification_deferred")), flags


def _gh_update_script_deferred_note() -> str:
    return (
        "Grasshopper did not confirm an accepted solve schedule; the script source was "
        "written, but compilation is not yet verified. Inspect the canvas and solver "
        "state before requesting another solve."
    )


def _gh_update_script_has_target_compile_errors(data: dict[str, Any]) -> bool:
    return bool(data.get("component_errors"))


def _gh_update_script_result_from_data(data: dict[str, Any]) -> dict[str, Any]:
    if _gh_update_script_has_target_compile_errors(data):
        data["message"] = "Source was written, but the target script component still has compile errors."
        return {
            "success": False,
            "message": data["message"],
            "data": data,
        }
    return {"success": True, "data": data}


_GH_SOLVE_RECEIPT_KEYS = frozenset({
    "schema",
    "receipt_id",
    "document_session_id",
    "mutation_epoch",
    "solution_run_epoch",
    "completed_solution_run_epoch",
    "status",
    "reason",
    "completion_signal",
    "issued_at",
    "completed_at",
})
# The companion adds this field when the receipt was issued in a document scope.
_GH_SOLVE_RECEIPT_DOCUMENT_KEY = "gh_document_id"
_GH_SOLVE_RECEIPT_IDENTITY_KEYS = (
    "receipt_id",
    "document_session_id",
    "mutation_epoch",
    _GH_SOLVE_RECEIPT_DOCUMENT_KEY,
)
_GH_SOLVE_RECEIPT_STATUSES = frozenset({
    "pending",
    "ready",
    "superseded",
    "document_replaced",
    "solver_locked",
    "unknown",
})


def _is_strict_nonnegative_int(value: Any) -> bool:
    return type(value) is int and value >= 0


def _validated_solve_readiness_receipt(value: Any) -> dict[str, Any] | None:
    """Return the exact managed receipt object only when its closed wire shape is valid."""

    if type(value) is not dict:
        return None
    if _GH_SOLVE_RECEIPT_DOCUMENT_KEY in value and not is_canonical_gh_document_id(
        value[_GH_SOLVE_RECEIPT_DOCUMENT_KEY]
    ):
        return None
    if frozenset(value) - {_GH_SOLVE_RECEIPT_DOCUMENT_KEY} != _GH_SOLVE_RECEIPT_KEYS:
        return None
    if value.get("schema") != "rook.gh_solve_readiness_receipt:v1":
        return None
    if not isinstance(value.get("receipt_id"), str) or not value["receipt_id"]:
        return None
    if not isinstance(value.get("document_session_id"), str) or not value["document_session_id"]:
        return None
    if not _is_strict_nonnegative_int(value.get("mutation_epoch")):
        return None
    solution_run_epoch = value.get("solution_run_epoch")
    if solution_run_epoch is not None and not _is_strict_nonnegative_int(solution_run_epoch):
        return None
    if not _is_strict_nonnegative_int(value.get("completed_solution_run_epoch")):
        return None
    if value.get("status") not in _GH_SOLVE_RECEIPT_STATUSES:
        return None
    for key in ("reason", "completion_signal", "completed_at"):
        if value.get(key) is not None and not isinstance(value[key], str):
            return None
    if not isinstance(value.get("issued_at"), str) or not value["issued_at"]:
        return None
    if value["status"] == "ready":
        if solution_run_epoch is None:
            return None
        if value["completed_solution_run_epoch"] != solution_run_epoch:
            return None
        if not isinstance(value.get("completion_signal"), str) or not value["completion_signal"]:
            return None
        if not isinstance(value.get("completed_at"), str) or not value["completed_at"]:
            return None
    elif value["status"] == "pending":
        if value.get("completion_signal") is not None or value.get("completed_at") is not None:
            return None
    return value


def _script_pipeline_incomplete(
    phase: str,
    *,
    component_created: bool,
    pins_configured: bool,
    component_guid: str | None,
    component_short_id: str | None,
    final_write_dispatched: bool,
    final_write_success: bool | None,
    solve_relevant_mutation_committed: bool | None,
    solve_readiness_receipt: Any,
    script_receipt: dict[str, Any] | None,
) -> dict[str, Any]:
    """Construct the sole closed failure shape for admitted script pipelines."""

    if phase not in {
        "component_creation",
        "pin_configuration",
        "source_write",
        "solve_readiness",
        "post_write_verification",
    }:
        raise ValueError(f"Unknown script pipeline phase: {phase}")
    return {
        "success": False,
        "data": {
            "error": "script_pipeline_incomplete",
            "phase": phase,
            "committed_preparatory": {
                "component_created": component_created,
                "pins_configured": pins_configured,
            },
            "component": {
                "guid": component_guid,
                "short_id": component_short_id,
            },
            "final_write": {
                "dispatched": final_write_dispatched,
                "success": final_write_success,
                "solve_relevant_mutation_committed": solve_relevant_mutation_committed,
            },
            "solve_readiness_receipt": solve_readiness_receipt,
            "script_receipt": script_receipt,
        },
    }


def _write_receipt_names_its_document(
    receipt: dict[str, Any], write_data: dict[str, Any]
) -> bool:
    """Require the receipt, the write reply and the scope to name one document."""

    context = current_gh_dispatch_context()
    expected = context.expected_gh_document_id if context is not None else None
    document_id = receipt.get(_GH_SOLVE_RECEIPT_DOCUMENT_KEY)
    if document_id != expected:
        return False
    return document_id is None or write_data.get("ghDocumentId") == document_id


def _script_write_evidence(
    result: Any,
) -> tuple[bool | None, bool | None, Any, dict[str, Any] | None]:
    """Separate exact returned evidence from its admitted managed authority."""

    success = result.get("success") if type(result) is dict else None
    if type(success) is not bool:
        success = None
    data = result.get("data") if type(result) is dict else None
    if type(data) is not dict:
        return success, None, None, None
    committed = data.get("solve_relevant_mutation_committed")
    if type(committed) is not bool:
        committed = None
    raw_receipt = data.get("solve_readiness_receipt")
    admitted_receipt = _validated_solve_readiness_receipt(raw_receipt)
    if admitted_receipt is not None and not _write_receipt_names_its_document(
        admitted_receipt, data
    ):
        admitted_receipt = None
    return success, committed, raw_receipt, admitted_receipt


def _wait_says_document_was_replaced(
    result: Any, issued_receipt: dict[str, Any]
) -> bool:
    """Recognize a wait that ended because its own document was replaced.

    The companion names the document that was active when the wait began, so the
    reply can still carry the expected ID.
    """

    data = result.get("data") if type(result) is dict else None
    if type(data) is not dict or data.get("wait_status") != "terminal":
        return False
    receipt = _validated_solve_readiness_receipt(data.get("receipt"))
    return (
        receipt is not None
        and receipt["status"] == "document_replaced"
        and all(
            receipt.get(key) == issued_receipt.get(key)
            for key in _GH_SOLVE_RECEIPT_IDENTITY_KEYS
        )
    )


async def _wait_for_gh_solve_readiness(
    receipt_id: str,
    port: int,
    *,
    timeout_ms: int = 10_000,
    issued_receipt: dict[str, Any] | None = None,
) -> dict[str, Any]:
    transport_timeout = httpx.Timeout(
        connect=TIMEOUT.connect,
        read=timeout_ms / 1000.0 + READINESS_TRANSPORT_GRACE_SECONDS,
        write=TIMEOUT.write,
        pool=TIMEOUT.pool,
    )

    async def send() -> dict[str, Any]:
        return await call_rhino(
            "/gh/wait-for-solve-readiness",
            "POST",
            {"readiness_receipt_id": receipt_id, "timeout_ms": timeout_ms},
            port=port,
            timeout=transport_timeout,
        )

    context = current_gh_dispatch_context()
    if (
        context is None
        or context.classification is not GhToolClassification.MUTATION
    ):
        return await send()

    # The companion accepts a wait only as an observation.
    with gh_dispatch_scope(
        GhDispatchContext(
            GhToolClassification.OBSERVATION, context.expected_gh_document_id
        )
    ):
        result = await send()
    if issued_receipt is not None and _wait_says_document_was_replaced(
        result, issued_receipt
    ):
        return refuse_changed_gh_document()
    # The nested scope drops a refusal when it ends, so record it here as well.
    return observe_gh_document_id(result)


def _validated_ready_wait_receipt(
    result: Any,
    issued_receipt: dict[str, Any],
) -> dict[str, Any] | None:
    if type(result) is not dict or result.get("success") is not True:
        return None
    data = result.get("data")
    if type(data) is not dict:
        return None
    issued_document_id = issued_receipt.get(_GH_SOLVE_RECEIPT_DOCUMENT_KEY)
    expected_keys = {"schema", "wait_status", "receipt"}
    if issued_document_id is not None:
        expected_keys.add("ghDocumentId")
    if set(data) != expected_keys or data.get("ghDocumentId") != issued_document_id:
        return None
    if data.get("schema") != "rook.gh_solve_readiness_wait_result:v1":
        return None
    if data.get("wait_status") != "ready":
        return None
    receipt = _validated_solve_readiness_receipt(data.get("receipt"))
    if receipt is None or receipt.get("status") != "ready":
        return None
    if receipt.get("solution_run_epoch") is None:
        return None
    if receipt.get("completed_solution_run_epoch") != receipt.get("solution_run_epoch"):
        return None
    for key in _GH_SOLVE_RECEIPT_IDENTITY_KEYS:
        if receipt.get(key) != issued_receipt.get(key):
            return None
    return receipt


async def _execute_gh_update_script(arguments: dict[str, Any], port: int) -> dict[str, Any]:
    guid = arguments.get("guid")
    if not guid:
        return {"success": False, "data": "Missing required parameter: guid"}
    code = arguments.get("code")
    if not isinstance(code, str) or not code.strip():
        return {"success": False, "data": "Missing required parameter: code"}

    component_guid: str | None = None
    component_short_id = guid if _is_gh_short_id(guid) else None
    final_write_dispatched = False
    final_write_success: bool | None = None
    final_write_committed: bool | None = None
    solve_receipt: Any = None
    script_receipt: dict[str, Any] | None = None

    def incomplete(phase: str) -> dict[str, Any]:
        return _script_pipeline_incomplete(
            phase,
            component_created=False,
            pins_configured=False,
            component_guid=component_guid,
            component_short_id=component_short_id,
            final_write_dispatched=final_write_dispatched,
            final_write_success=final_write_success,
            solve_relevant_mutation_committed=final_write_committed,
            solve_readiness_receipt=solve_receipt,
            script_receipt=script_receipt,
        )

    try:
        script_result = await call_rhino("/gh/script", "POST", {"guid": guid}, port=port)
        if not script_result.get("success"):
            return incomplete("source_write")
        script_data = script_result.get("data", {})

        component_result = await call_rhino("/gh/component", "GET", {"guid": guid}, port=port)
        if not component_result.get("success"):
            return incomplete("source_write")
        component_data = component_result.get("data", {})
        if isinstance(component_data, dict):
            known_guid = _dict_get_ci(component_data, "guid")
            if isinstance(known_guid, str) and known_guid:
                component_guid = known_guid

        runtime = _classify_gh_update_script_runtime(
            script_data,
            component_data,
            requested_language=arguments.get("language", "auto"),
        )

        params = None
        if isinstance(component_data, dict):
            params = component_data.get("Params") or component_data.get("params")
        params_readable = isinstance(params, dict)
        inputs, outputs = _gh_component_params_to_script_pin_defs(params)

        prepared = _prepare_gh_update_script_source(
            code=code,
            mode=arguments.get("mode", "auto"),
            runtime=runtime,
            inputs=inputs,
            outputs=outputs,
            python_preamble=bool(arguments.get("python_preamble", True)),
        )
        if (
            runtime["component_type"] in ("CSharpComponent", "CSharpScriptComponent")
            and prepared["mode_used"] == "body"
            and prepared["wrapped"]
            and not params_readable
        ):
            raise ValueError(
                "current pins could not be read for C# body wrapping. "
                "Use raw gh_set_script with full source, or inspect/fix the component "
                "so current pins are available."
            )

        final_write_dispatched = True
        write_result = await call_rhino(
            "/gh/script",
            "POST",
            {"guid": guid, "script": prepared["source"]},
            port=port,
        )
        (
            final_write_success,
            final_write_committed,
            solve_receipt,
            admitted_solve_receipt,
        ) = _script_write_evidence(write_result)
        if final_write_success is not True or final_write_committed is not True:
            return incomplete("source_write")
        if admitted_solve_receipt is None:
            return incomplete("solve_readiness")
        solve_receipt = admitted_solve_receipt
        write_data = write_result.get("data", {})
        resolved_guid = _gh_update_script_resolved_guid(
            caller_guid=guid,
            component_data=component_data,
            script_data=script_data,
            write_data=write_data,
        )
        if not isinstance(resolved_guid, str) or not resolved_guid:
            return incomplete("source_write")
        component_guid = resolved_guid

        verification_method = "gh_errors"
        check_errors_requested = bool(arguments.get("check_errors", True))
        _, solver_flags = _gh_update_script_should_defer(write_data)
        if not check_errors_requested:
            if solve_receipt["status"] not in {"pending", "ready"}:
                return incomplete("solve_readiness")
            verification_method = "none"
            error_summary = _empty_gh_update_script_error_summary()
        else:
            try:
                wait_result = await _wait_for_gh_solve_readiness(
                    solve_receipt["receipt_id"],
                    port,
                    issued_receipt=solve_receipt,
                )
            except Exception:
                return incomplete("solve_readiness")
            if _validated_ready_wait_receipt(wait_result, solve_receipt) is None:
                return incomplete("solve_readiness")
            error_summary = _summarize_gh_update_script_errors(
                await call_rhino("/gh/errors", "GET", {}, port=port),
                resolved_guid,
            )
            if (
                _is_gh_short_id(guid)
                and not error_summary.get("component_errors")
                and not error_summary.get("component_warnings")
                and (
                    error_summary.get("canvas_error_count", 0) > 0
                    or error_summary.get("canvas_warning_count", 0) > 0
                )
            ):
                snapshot_result = await call_rhino(
                    "/gh/snapshot",
                    "POST",
                    {
                        "include_data": True,
                        "max_preview_items": 3,
                        "readiness_receipt_id": solve_receipt["receipt_id"],
                    },
                    port=port,
                )
                snapshot_summary = _summarize_gh_update_script_snapshot(snapshot_result, guid)
                if snapshot_summary.get("component_errors") or snapshot_summary.get("component_warnings"):
                    verification_method = "gh_snapshot_fallback"
                    error_summary = snapshot_summary
                elif snapshot_summary.get("snapshot_check_failed"):
                    verification_method = "gh_snapshot_fallback"
                    error_summary["snapshot_check_failed"] = snapshot_summary["snapshot_check_failed"]
        data: dict[str, Any] = {
            "guid": resolved_guid,
            "detected_runtime": runtime["detected_runtime"],
            "detected_language": runtime["detected_language"],
            "mode_used": prepared["mode_used"],
            "wrapped": prepared["wrapped"],
            "inputs_used": inputs,
            "outputs_used": outputs,
            "script_length": len(prepared["source"]),
            **error_summary,
        }
        data.update(solver_flags)
        if resolved_guid != guid:
            data["target_guid"] = guid
        data["solve_relevant_mutation_committed"] = final_write_committed
        data["solve_readiness_receipt"] = solve_receipt

        if (
            runtime["detected_language"] == "csharp"
            and prepared["mode_used"] == "body"
            and data["component_errors"]
        ):
            input_names = ", ".join(pin["name"] for pin in inputs) or "(none)"
            output_names = ", ".join(pin["name"] for pin in outputs) or "(none)"
            data["recovery_hint"] = (
                f"Current inputs are {input_names}; outputs are {output_names}. "
                "To change the signature, call gh_set_script_pins first, then retry gh_update_script."
            )

        unavailable_note = None
        if data.get("snapshot_check_failed"):
            unavailable_note = data["snapshot_check_failed"]
        elif data.get("error_check_failed"):
            unavailable_note = data["error_check_failed"]

        script_receipt = build_script_receipt(
            operation="update",
            language=data.get("detected_language", "unknown"),
            mutation_status="written",
            mutation_method="gh_script_write",
            component_guid=resolved_guid,
            mode_used=prepared["mode_used"],
            wrapped=prepared["wrapped"],
            pins_in=inputs,
            pins_out=outputs,
            input_code_length=len(code),
            prepared_source_length=len(prepared["source"]),
            full_source_detected=(
                runtime["detected_language"] == "csharp"
                and prepared["mode_used"] == "full_source"
                and not prepared["wrapped"]
            ),
            component_errors=data.get("component_errors", []),
            component_warnings=data.get("component_warnings", []),
            unrelated_error_count=data.get("unrelated_error_count"),
            unrelated_warning_count=data.get("unrelated_warning_count"),
            verification_method=verification_method,
            requested_guid=guid,
            include_requested_guid=_is_gh_short_id(guid),
            recovery_hint=data.get("recovery_hint"),
            deferred=not check_errors_requested,
            not_requested=not check_errors_requested,
            unavailable_note=unavailable_note,
            verification_note=data.get("verification_note"),
        )
        data["script_receipt"] = script_receipt

        if data.get("error_check_failed") or data.get("snapshot_check_failed"):
            return incomplete("post_write_verification")
        if _gh_update_script_has_target_compile_errors(data):
            return incomplete("post_write_verification")

        return {"success": True, "data": data}
    except Exception:
        phase = (
            "post_write_verification"
            if final_write_success is not None
            else "source_write"
        )
        return incomplete(phase)


def _extract_gh_result_guid(result: dict) -> str | None:
    """Extract a created/affected GH object guid from a tool result."""
    data = result.get("data")
    if not isinstance(data, dict):
        return None
    return data.get("Guid") or data.get("guid")


def _normalize_gh_guid_list(value: Any) -> list[str]:
    """Normalize user/result guid inputs into a compact string list."""
    if value is None:
        return []
    if isinstance(value, str):
        return [value] if value else []
    if isinstance(value, list):
        return [item for item in value if isinstance(item, str) and item]
    return []


class _GhScriptHandoffRequired(Exception):
    """Control-flow exception raised when `gh_execute_intent` would create
    a script component via `/gh/create-component`. Carries the structured
    handoff response; caught at the `gh_execute_intent` case-arm's outer
    try/except boundary and returned verbatim as the tool result.

    Exception-based bypass chosen over boolean-guard sprinkles because the
    batch-execution block downstream of the check is ~500 lines with
    tail-dependent locals (`wiring_results`, `values_applied`, etc.) whose
    initialization lives inside the batch/fallback branches. A single
    raise keeps the flow surgical; the matching except is the only
    new pattern at the tail.
    """

    def __init__(self, response: dict[str, Any]):
        super().__init__(response.get("data", "handoff_required"))
        self.response = response


def _check_script_component_handoff(
    components: list[dict[str, Any]] | None,
    request: Mapping[str, Any] | None = None,
) -> dict[str, Any] | None:
    """Compatibility wrapper for the retired intent route's resolved list."""

    return resolved_script_handoff(
        "gh_execute_intent",
        request or {},
        components,
    )


def _summarize_gh_create_script_verification(errors_result: Any, component_guid: str) -> dict[str, Any]:
    summary = {
        "component_errors": [],
        "component_warnings": [],
        "unrelated_error_count": 0,
        "unrelated_warning_count": 0,
        "unavailable_note": None,
    }
    if isinstance(errors_result, dict) and errors_result.get("success") is False:
        summary["component_errors"] = None
        summary["component_warnings"] = None
        summary["unrelated_error_count"] = None
        summary["unrelated_warning_count"] = None
        summary["unavailable_note"] = errors_result.get(
            "data",
            "Unknown /gh/errors failure",
        )
        return summary

    data = errors_result
    if isinstance(errors_result, dict):
        wrapped_data = _dict_get_ci(errors_result, "data")
        if wrapped_data is not None:
            data = wrapped_data
    if not isinstance(data, dict):
        summary["component_errors"] = None
        summary["component_warnings"] = None
        summary["unrelated_error_count"] = None
        summary["unrelated_warning_count"] = None
        summary["unavailable_note"] = "Invalid /gh/errors response"
        return summary

    errors = _dict_get_ci(data, "errors")
    warnings = _dict_get_ci(data, "warnings")
    if not isinstance(errors, list) or not isinstance(warnings, list):
        summary["component_errors"] = None
        summary["component_warnings"] = None
        summary["unrelated_error_count"] = None
        summary["unrelated_warning_count"] = None
        summary["unavailable_note"] = "Malformed /gh/errors response"
        return summary

    component_guid_lower = str(component_guid).lower()
    seen: set[tuple[str, str, str]] = set()

    def _add_messages(entry_guid: Any, kind: str, messages: Any) -> None:
        for message in _gh_update_script_messages(messages):
            dedupe_key = (str(entry_guid or ""), kind, repr(message))
            if dedupe_key in seen:
                continue
            seen.add(dedupe_key)
            is_component = isinstance(entry_guid, str) and entry_guid.lower() == component_guid_lower
            if kind == "errors":
                if is_component:
                    summary["component_errors"].append(message)
                else:
                    summary["unrelated_error_count"] += 1
            else:
                if is_component:
                    summary["component_warnings"].append(message)
                else:
                    summary["unrelated_warning_count"] += 1

    for entry in errors:
        if not isinstance(entry, dict):
            continue
        entry_guid = _dict_get_ci(entry, "guid")
        messages = _dict_get_ci(entry, "errors")
        if messages is None:
            messages = _dict_get_ci(entry, "messages")
        if messages is None:
            messages = _dict_get_ci(entry, "message")
        _add_messages(entry_guid, "errors", messages)

    for entry in warnings:
        if not isinstance(entry, dict):
            continue
        entry_guid = _dict_get_ci(entry, "guid")
        messages = _dict_get_ci(entry, "warnings")
        if messages is None:
            messages = _dict_get_ci(entry, "messages")
        if messages is None:
            messages = _dict_get_ci(entry, "message")
        _add_messages(entry_guid, "warnings", messages)

    return summary


def _gh_create_script_result_from_data(data: dict[str, Any]) -> dict[str, Any]:
    if data.get("compilation_errors"):
        data["message"] = "Component was created, but the target script component has compile errors."
        return {
            "success": False,
            "message": data["message"],
            "data": data,
        }
    return {"success": True, "data": data}


async def _execute_gh_create_script(
    language: Any,
    arguments: dict[str, Any],
    port: int,
    *,
    tool_name: str = "gh_create_script",
    defer_verification: bool = False,
) -> dict[str, Any]:
    """Create a Grasshopper script component (Python 3 or C#) in one transaction.

    Creates the component by fixed RhinoCode GUID, configures pins, injects
    code (with language-appropriate preamble / wrapper), and reads back any
    compilation errors. Unified implementation that backs the `gh_create_script`
    MCP tool and the `gh_create_python_script` / `gh_create_csharp_script`
    aliases — all three dispatchers call this helper.

    The `tool_name` keyword arg is used only in the generic exception wrapper
    so alias callers see their historical prefix
    (`gh_create_python_script failed: ...` / `gh_create_csharp_script failed: ...`)
    on unexpected errors, preserving pre-PR-2 alias back-compat at the
    failure surface as well as the success surface.

    Contract (response shape, all entry points):
        success:
            {"success": True, "data": {
                "component_guid": str,
                "pins_in": list[dict],
                "pins_out": list[dict],
                "position": {"x": number, "y": number},
                "name": str,                     # echo or default_name
                "code_length": int,              # length of prepared full script
                "compilation_errors": [...],     # only if present
                "warning": str,                  # only if compilation_errors present
                "script_receipt": dict,          # additive; old fields preserved
            }}
        admitted pipeline failure:
            {"success": False, "data": {
                "error": "script_pipeline_incomplete",
                "phase": str,
                "committed_preparatory": dict,
                "component": dict,
                "final_write": dict,
                "solve_readiness_receipt": dict | None,
                "script_receipt": dict | None,
            }}

    Ambiguity posture: `language` missing / not in {"python","csharp"} returns
    structured invalid_input naming both valid choices; no silent default.
    """
    if language not in _GH_SCRIPT_LANGUAGE_CONFIGS:
        received = repr(language) if language is not None else "None"
        return {
            "success": False,
            "data": (
                "Invalid or missing 'language'. "
                "Choose 'python' or 'csharp' "
                f"(received: {received})."
            ),
        }

    config = _GH_SCRIPT_LANGUAGE_CONFIGS[language]

    code = arguments.get("code")
    if not code:
        return {"success": False, "data": "Missing required parameter: code"}

    name = arguments.get("name")
    x = arguments.get("x", 200)
    y = arguments.get("y", 200)

    component_created = False
    pins_configured = False
    component_guid: str | None = None
    component_short_id: str | None = None
    final_write_dispatched = False
    final_write_success: bool | None = None
    final_write_committed: bool | None = None
    solve_receipt: Any = None
    script_receipt: dict[str, Any] | None = None

    def incomplete(phase: str) -> dict[str, Any]:
        return _script_pipeline_incomplete(
            phase,
            component_created=component_created,
            pins_configured=pins_configured,
            component_guid=component_guid,
            component_short_id=component_short_id,
            final_write_dispatched=final_write_dispatched,
            final_write_success=final_write_success,
            solve_relevant_mutation_committed=final_write_committed,
            solve_readiness_receipt=solve_receipt,
            script_receipt=script_receipt,
        )

    try:
        pin_defs_in = _normalize_gh_script_pins(
            arguments.get("pins_in", []),
            default_optional=True,
        )
        pin_defs_out = _normalize_gh_script_pins(arguments.get("pins_out", []))
        if not pin_defs_in and not pin_defs_out:
            raise ValueError("Must provide at least pins_in or pins_out")

        if language == "csharp":
            preflight = preflight_csharp_script(
                code=code,
                pins_in=pin_defs_in,
                pins_out=pin_defs_out,
                mode="auto",
            )
            if not preflight.ok:
                return {
                    "success": False,
                    "data": f"C# script preflight failed: {preflight.message}",
                }

        # Language-specific code preparation
        if language == "python":
            preamble = _build_gh_python_preamble(pin_defs_in)
            postamble = _build_gh_python_output_postamble(pin_defs_out)
            full_script = preamble + code + postamble
            mode_used = "body"
            wrapped = bool(preamble or postamble)
            full_source_detected = False
        else:  # csharp
            full_script = _build_gh_csharp_wrapper(code, pin_defs_in, pin_defs_out)
            full_source_detected = is_recognized_csharp_full_source(code)
            mode_used = "full_source" if full_source_detected else "body"
            wrapped = not full_source_detected

        # Step 1: Create the component by fixed RhinoCode GUID.
        create_result = await call_rhino(
            "/gh/create-component", "POST",
            {"guid": config["guid"], "x": x, "y": y},
            port=port,
        )
        if type(create_result) is not dict or create_result.get("success") is not True:
            return incomplete("component_creation")
        component_created = True

        cdata = create_result.get("data")
        if not isinstance(cdata, dict):
            return incomplete("component_creation")
        raw_component_guid = cdata.get("guid") or cdata.get("Guid")
        if not isinstance(raw_component_guid, str) or not raw_component_guid:
            return incomplete("component_creation")
        component_guid = raw_component_guid
        raw_short_id = cdata.get("short_id") or cdata.get("shortId")
        component_short_id = raw_short_id if isinstance(raw_short_id, str) and raw_short_id else None

        # Step 2: Configure pins.
        params_payload: dict[str, Any] = {
            "guid": component_guid,
            "inputs": _gh_script_pin_defs_to_payload(pin_defs_in),
            "outputs": _gh_script_pin_defs_to_payload(pin_defs_out),
        }
        if name:
            params_payload["nick"] = name

        params_result = await call_rhino(
            "/gh/script-params", "POST",
            params_payload,
            port=port,
        )
        if type(params_result) is not dict or params_result.get("success") is not True:
            return incomplete("pin_configuration")
        pins_configured = True

        # Step 3: Inject the script.
        final_write_dispatched = True
        script_result = await call_rhino(
            "/gh/script", "POST",
            {"guid": component_guid, "script": full_script},
            port=port,
        )
        (
            final_write_success,
            final_write_committed,
            solve_receipt,
            admitted_solve_receipt,
        ) = _script_write_evidence(script_result)
        if final_write_success is not True or final_write_committed is not True:
            return incomplete("source_write")
        if admitted_solve_receipt is None:
            return incomplete("solve_readiness")
        solve_receipt = admitted_solve_receipt

        script_data = script_result["data"]
        # Step 4: verify only after the managed receipt reaches a ready state.
        if defer_verification:
            if solve_receipt["status"] not in {"pending", "ready"}:
                return incomplete("solve_readiness")
            verification_summary = {
                "component_errors": [],
                "component_warnings": [],
                "unrelated_error_count": None,
                "unrelated_warning_count": None,
                "unavailable_note": "Verification deferred by the Grasshopper script write.",
            }
        else:
            try:
                wait_result = await _wait_for_gh_solve_readiness(
                    solve_receipt["receipt_id"],
                    port,
                    issued_receipt=solve_receipt,
                )
            except Exception:
                return incomplete("solve_readiness")
            if _validated_ready_wait_receipt(wait_result, solve_receipt) is None:
                return incomplete("solve_readiness")
            errors_result = await call_rhino(
                "/gh/errors", "GET", {}, port=port,
            )
            verification_summary = _summarize_gh_create_script_verification(
                errors_result,
                component_guid,
            )
        component_errors = verification_summary.get("component_errors")
        component_warnings = verification_summary.get("component_warnings")

        data: dict[str, Any] = {
            "component_guid": component_guid,
            "pins_in": pin_defs_in,
            "pins_out": pin_defs_out,
            "position": {"x": x, "y": y},
            "name": name or config["default_name"],
            "code_length": len(full_script),
        }
        data["verification_deferred"] = defer_verification
        if "solve_scheduled" in script_data:
            data["solve_scheduled"] = script_data["solve_scheduled"]
        data["solve_relevant_mutation_committed"] = final_write_committed
        data["solve_readiness_receipt"] = solve_receipt
        if component_errors:
            data["compilation_errors"] = component_errors
            data["warning"] = "Component placed but has compilation errors"
        script_receipt = build_script_receipt(
            operation="create",
            language=language,
            mutation_status="created",
            mutation_method="gh_create_component_then_script",
            component_guid=component_guid,
            mode_used=mode_used,
            wrapped=wrapped,
            pins_in=pin_defs_in,
            pins_out=pin_defs_out,
            input_code_length=len(code),
            prepared_source_length=len(full_script),
            full_source_detected=full_source_detected,
            component_errors=component_errors,
            component_warnings=component_warnings,
            unrelated_error_count=verification_summary.get("unrelated_error_count"),
            unrelated_warning_count=verification_summary.get("unrelated_warning_count"),
            verification_method=("none" if defer_verification else "gh_errors"),
            deferred=defer_verification,
            unavailable_note=verification_summary.get("unavailable_note"),
        )
        data["script_receipt"] = script_receipt
        if verification_summary.get("unavailable_note") and not defer_verification:
            return incomplete("post_write_verification")
        if component_errors:
            return incomplete("post_write_verification")
        return {"success": True, "data": data}

    except Exception:
        if final_write_success is not None:
            phase = "post_write_verification"
        elif pins_configured:
            phase = "source_write"
        elif component_created:
            phase = "pin_configuration"
        else:
            phase = "component_creation"
        return incomplete(phase)


async def _execute_gh_set_script_pins(arguments: dict[str, Any], port: int) -> dict[str, Any]:
    guid = arguments.get("guid")
    if not guid:
        return {"success": False, "data": "Missing required parameter: guid"}

    has_changes = any(
        key in arguments
        for key in ("pins_in", "pins_out", "input_updates", "output_updates", "name", "description")
    )
    if not has_changes:
        return {
            "success": False,
            "data": "Nothing to update. Provide pins_in/pins_out, input_updates/output_updates, name, or description.",
        }

    try:
        component_result = await call_rhino("/gh/component", "GET", {"guid": guid}, port=port)
        if not component_result.get("success"):
            return component_result

        component_data = component_result.get("data", {})
        params = None
        if isinstance(component_data, dict):
            params = component_data.get("Params") or component_data.get("params")
        inputs, outputs = _gh_component_params_to_script_pin_defs(params)

        if "pins_in" in arguments:
            inputs = _normalize_gh_script_pins(arguments.get("pins_in"), default_optional=True)
        if "pins_out" in arguments:
            outputs = _normalize_gh_script_pins(arguments.get("pins_out"))

        inputs = _apply_gh_script_pin_updates(inputs, arguments.get("input_updates"), direction="input")
        outputs = _apply_gh_script_pin_updates(outputs, arguments.get("output_updates"), direction="output")

        payload: dict[str, Any] = {
            "guid": guid,
            "inputs": _gh_script_pin_defs_to_payload(inputs),
            "outputs": _gh_script_pin_defs_to_payload(outputs),
        }
        if "name" in arguments and arguments.get("name"):
            payload["nick"] = arguments["name"]
        if "description" in arguments:
            payload["description"] = arguments.get("description")

        result = await call_rhino("/gh/script-params", "POST", payload, port=port)
        if result.get("success") and isinstance(result.get("data"), dict):
            result["data"]["pins_in"] = inputs
            result["data"]["pins_out"] = outputs
            if payload.get("nick"):
                result["data"]["name"] = payload["nick"]
            if "description" in payload:
                result["data"]["description"] = payload.get("description")
        return result
    except Exception as exc:
        return {"success": False, "data": f"gh_set_script_pins failed: {exc}"}


# =============================================================================
# Knowledge-Aware GH Tool Wrappers
# These wrap internal GH tools with query→execute→observe pattern
# =============================================================================

import uuid as uuid_module


def _gh_connection_selector(arguments: dict, side: str) -> str:
    """Return a stable, tagged identity for a submitted connection selector."""
    index_key = f"{side}Index"
    param_key = f"{side}Param"
    if index_key in arguments:
        return f"index:{arguments[index_key]}"

    param = arguments.get(param_key)
    if isinstance(param, int) and not isinstance(param, bool):
        return f"index:{param}"
    if isinstance(param, str) and param:
        return f"name:{param}"
    return "implicit:singleton"


def _gh_resolved_connection_selector(
    result: dict,
    side: str,
    fallback: str,
) -> tuple[str, str]:
    """Read the resolved endpoint GUID and selector returned by /gh/connect."""
    data = result.get("data") if isinstance(result.get("data"), dict) else {}
    endpoint = data.get(side) or data.get(side.capitalize())
    if not isinstance(endpoint, dict):
        return "", fallback

    guid = endpoint.get("guid") or endpoint.get("Guid") or ""
    index = endpoint.get("index", endpoint.get("Index"))
    if isinstance(index, int) and not isinstance(index, bool):
        return str(guid), f"index:{index}"

    param = endpoint.get("param") or endpoint.get("Param")
    if isinstance(param, str) and param:
        return str(guid), f"name:{param}"
    return str(guid), fallback


async def _execute_gh_connect_with_knowledge(arguments: dict, port: int) -> dict:
    """Execute gh_connect with knowledge awareness.

    1. Query operation knowledge for wiring gotchas
    2. Execute the connection
    3. Track failure or check for correction
    4. Return enriched result with observation_id and correction info
    """
    from rook.learning.gh_knowledge import gh_query_operation, get_gh_knowledge_store

    observation_id = str(uuid_module.uuid4())[:8]
    source_selector = _gh_connection_selector(arguments, "source")
    target_selector = _gh_connection_selector(arguments, "target")
    context = {
        "source_guid": arguments.get("sourceGuid"),
        "target_guid": arguments.get("targetGuid"),
        "source_selector": source_selector,
        "target_selector": target_selector,
        "param": target_selector,
    }

    # Query operation knowledge
    op_knowledge = gh_query_operation("wire", context)
    gotchas = [g.get("message") for g in op_knowledge.get("gotchas", [])]

    # Execute the actual connection
    result = await call_rhino("/gh/connect", "POST", arguments, port=port)

    # Determine success
    success = result.get("success", False)
    if isinstance(result.get("data"), dict):
        success = result["data"].get("success", success)

    # Track or check correction
    correction_detected = False
    correction_info = None

    if not success:
        error_msg = str(result.get("data", "Connection failed"))
        _track_gh_failure("wire", context, error_msg)
    else:
        correction_info = _check_for_gh_correction("wire", context, True)
        if correction_info:
            correction_detected = True
        # Update staleness on injected gotchas
        if gotchas:
            get_gh_knowledge_store().record_gotcha_success("wire")

    # Enrich result
    if isinstance(result.get("data"), dict):
        result["data"]["observation_id"] = observation_id
        result["data"]["correction_detected"] = correction_detected
        if correction_info:
            result["data"]["correction_info"] = correction_info
        if gotchas:
            result["data"]["gotchas"] = gotchas
    else:
        result["observation_id"] = observation_id
        result["correction_detected"] = correction_detected

    # Preserve submitted selector fields while recording the route-authoritative
    # resolved endpoints for the connection history.
    session_params = {
        "source": arguments.get("sourceGuid"),
        "target": arguments.get("targetGuid"),
    }
    for selector_key in ("sourceParam", "sourceIndex", "targetParam", "targetIndex"):
        if selector_key in arguments:
            session_params[selector_key] = arguments[selector_key]
    session_params["sourceSelector"] = source_selector
    session_params["targetSelector"] = target_selector
    session_params["param"] = target_selector

    source_guid, resolved_source_selector = _gh_resolved_connection_selector(
        result,
        "source",
        source_selector,
    )
    target_guid, resolved_target_selector = _gh_resolved_connection_selector(
        result,
        "target",
        target_selector,
    )
    entry_id = await _record_gh_to_session(
        action="gh_connect",
        params=session_params,
        result=result,
        port=port,
        connections_made=[(
            source_guid or arguments.get("sourceGuid", ""),
            resolved_source_selector,
            target_guid or arguments.get("targetGuid", ""),
            resolved_target_selector,
        )] if success else None,
    )
    if entry_id and isinstance(result.get("data"), dict):
        result["data"]["_entry_id"] = entry_id

    return result


async def _execute_gh_set_value_with_knowledge(arguments: dict, port: int) -> dict:
    """Execute gh_set_value with knowledge awareness."""
    from rook.learning.gh_knowledge import gh_query_operation, get_gh_knowledge_store

    observation_id = str(uuid_module.uuid4())[:8]
    context = {
        "target_guid": arguments.get("guid"),
        "value": arguments.get("value"),
    }

    # Query operation knowledge
    op_knowledge = gh_query_operation("set_value", context)
    gotchas = [g.get("message") for g in op_knowledge.get("gotchas", [])]

    # Execute the actual set value
    result = await call_rhino("/gh/value", "POST", arguments, port=port)

    # Determine success
    success = result.get("success", False)
    if isinstance(result.get("data"), dict):
        success = result["data"].get("success", success)

    # Track or check correction
    correction_detected = False
    correction_info = None

    if not success:
        error_msg = str(result.get("data", "Set value failed"))
        _track_gh_failure("set_value", context, error_msg)
    else:
        correction_info = _check_for_gh_correction("set_value", context, True)
        if correction_info:
            correction_detected = True
        if gotchas:
            get_gh_knowledge_store().record_gotcha_success("set_value")

    # Enrich result
    if isinstance(result.get("data"), dict):
        result["data"]["observation_id"] = observation_id
        result["data"]["correction_detected"] = correction_detected
        if correction_info:
            result["data"]["correction_info"] = correction_info
        if gotchas:
            result["data"]["gotchas"] = gotchas
    else:
        result["observation_id"] = observation_id
        result["correction_detected"] = correction_detected

    # Record to session history
    entry_id = await _record_gh_to_session(
        action="gh_set_value",
        params={"guid": arguments.get("guid"), "value": arguments.get("value")},
        result=result,
        port=port,
        components_affected=[arguments.get("guid")] if arguments.get("guid") and success else None,
    )
    if entry_id and isinstance(result.get("data"), dict):
        result["data"]["_entry_id"] = entry_id

    return result


async def _execute_gh_delete_with_knowledge(arguments: dict, port: int) -> dict:
    """Execute gh_delete with knowledge awareness."""
    from rook.learning.gh_knowledge import gh_query_operation, get_gh_knowledge_store

    observation_id = str(uuid_module.uuid4())[:8]
    guids = arguments.get("guids", [])
    context = {
        "guids": guids,
    }

    # Query operation knowledge
    op_knowledge = gh_query_operation("delete", context)
    gotchas = [g.get("message") for g in op_knowledge.get("gotchas", [])]

    # Execute the actual delete
    result = await call_rhino("/gh/delete", "POST", arguments, port=port)

    # Determine success
    success = result.get("success", False)
    if isinstance(result.get("data"), dict):
        success = result["data"].get("success", success)

    # Track or check correction
    correction_detected = False
    correction_info = None

    if not success:
        error_msg = str(result.get("data", "Delete failed"))
        _track_gh_failure("delete", context, error_msg)
    else:
        correction_info = _check_for_gh_correction("delete", context, True)
        if correction_info:
            correction_detected = True
        if gotchas:
            get_gh_knowledge_store().record_gotcha_success("delete")

    # Enrich result
    if isinstance(result.get("data"), dict):
        result["data"]["observation_id"] = observation_id
        result["data"]["correction_detected"] = correction_detected
        if correction_info:
            result["data"]["correction_info"] = correction_info
        if gotchas:
            result["data"]["gotchas"] = gotchas
    else:
        result["observation_id"] = observation_id
        result["correction_detected"] = correction_detected

    # Record to session history
    entry_id = await _record_gh_to_session(
        action="gh_delete",
        params={"guids": guids},
        result=result,
        port=port,
        components_deleted=guids if success else None,
    )
    if entry_id and isinstance(result.get("data"), dict):
        result["data"]["_entry_id"] = entry_id

    return result


async def _execute_gh_disconnect_with_knowledge(arguments: dict, port: int) -> dict:
    """Execute gh_disconnect with knowledge awareness."""
    from rook.learning.gh_knowledge import gh_query_operation, get_gh_knowledge_store

    observation_id = str(uuid_module.uuid4())[:8]
    context = {
        "source_guid": arguments.get("sourceGuid"),
        "target_guid": arguments.get("targetGuid"),
        "param": arguments.get("targetParam"),
    }

    # Query operation knowledge
    op_knowledge = gh_query_operation("disconnect", context)
    gotchas = [g.get("message") for g in op_knowledge.get("gotchas", [])]

    # Execute the actual disconnect
    result = await call_rhino("/gh/disconnect", "POST", arguments, port=port)

    # Determine success
    success = result.get("success", False)
    if isinstance(result.get("data"), dict):
        success = result["data"].get("success", success)

    # Track or check correction
    correction_detected = False
    correction_info = None

    if not success:
        error_msg = str(result.get("data", "Disconnect failed"))
        _track_gh_failure("disconnect", context, error_msg)
    else:
        correction_info = _check_for_gh_correction("disconnect", context, True)
        if correction_info:
            correction_detected = True
        if gotchas:
            get_gh_knowledge_store().record_gotcha_success("disconnect")

    # Enrich result
    if isinstance(result.get("data"), dict):
        result["data"]["observation_id"] = observation_id
        result["data"]["correction_detected"] = correction_detected
        if correction_info:
            result["data"]["correction_info"] = correction_info
        if gotchas:
            result["data"]["gotchas"] = gotchas
    else:
        result["observation_id"] = observation_id
        result["correction_detected"] = correction_detected

    # Record to session history
    entry_id = await _record_gh_to_session(
        action="gh_disconnect",
        params={"source": arguments.get("sourceGuid"), "target": arguments.get("targetGuid"), "param": arguments.get("targetParam")},
        result=result,
        port=port,
        connections_removed=[(arguments.get("sourceGuid", ""), "output", arguments.get("targetGuid", ""), arguments.get("targetParam", ""))] if success else None,
    )
    if entry_id and isinstance(result.get("data"), dict):
        result["data"]["_entry_id"] = entry_id

    return result


def _regenerate_tiered_knowledge(command: str | None = None) -> dict:
    """Regenerate condensed/tiered knowledge for a specific command or all commands.

    Called automatically after consolidation to keep tiered knowledge in sync.

    Args:
        command: Specific command to tier (e.g., "-PointLight"). If None, tiers all commands.

    Returns stats about the regeneration.
    """
    import json

    try:
        knowledge_path = DEFAULT_OBSERVATION_STORE_PATH / "command_knowledge.json"
        structure_path = DEFAULT_OBSERVATION_STORE_PATH / "command_structure.json"
        output_path = DEFAULT_OBSERVATION_STORE_PATH / "condensed_command_knowledge.json"

        # Only regenerate if knowledge file exists
        if not knowledge_path.exists():
            return {"regenerated": False, "reason": "No command_knowledge.json found"}

        from .learning.command_consolidator import CommandTieringSystem

        tiering = CommandTieringSystem(
            knowledge_path=str(knowledge_path),
            structure_path=str(structure_path),
            output_path=str(output_path),
        )

        if command:
            # Tier only the specific command and update the condensed store
            commands, _ = tiering.load_data()

            # Normalize command name (handle with/without dash)
            cmd_key = command if command in commands else f"-{command.lstrip('-')}"

            if cmd_key not in commands:
                return {"regenerated": False, "reason": f"Command {command} not found in knowledge"}

            # Generate tiers for just this command
            tiered = tiering.generate_tiers_for_command(cmd_key, commands[cmd_key])

            # Load existing condensed knowledge and update it
            if output_path.exists():
                with open(output_path, "r", encoding="utf-8") as f:
                    condensed_data = json.load(f)
            else:
                condensed_data = {"commands": {}, "metadata": {}}

            # Update the specific command
            condensed_data["commands"][cmd_key] = tiered.to_dict()

            # Save back
            with open(output_path, "w", encoding="utf-8") as f:
                json.dump(condensed_data, f, indent=2)

            # Invalidate the in-memory cache so subsequent queries see the new data
            invalidate_condensed_command_cache()

            return {
                "regenerated": True,
                "command": cmd_key,
                "mode": "single_command",
            }
        else:
            # Tier all commands (slow - use sparingly)
            store = tiering.generate_all_tiers()

            # Invalidate the in-memory cache so subsequent queries see the new data
            invalidate_condensed_command_cache()

            return {
                "regenerated": True,
                "commands_tiered": store.command_count,
                "token_savings": f"{store.reduction_percent:.1f}%",
                "mode": "all_commands",
            }
    except Exception as e:
        logger.error(f"Failed to regenerate tiered knowledge: {e}")
        return {"regenerated": False, "error": str(e)}


async def _poll_for_prompt_change(
    call_rhino_func,
    previous_prompt: str | None,
    timeout_ms: int = 2000,
    poll_interval_ms: int = 100,
    stable_count_required: int = 2
) -> dict:
    """
    Poll until the command prompt changes from the previous value.

    This solves the stale prompt bug where Rhino hasn't updated its CommandPrompt
    property yet when we read it after sending a command.

    Args:
        call_rhino_func: The async function to call Rhino endpoints
        previous_prompt: The prompt text before the command was sent
        timeout_ms: Maximum time to wait for change (default 2000ms)
        poll_interval_ms: Time between polls (default 100ms)
        stable_count_required: Number of consecutive same readings to consider stable

    Returns:
        The prompt response dict with updated prompt data
    """
    import asyncio

    elapsed = 0
    stable_count = 0
    last_prompt = None
    last_response = None

    # Initial delay to let Rhino process
    await asyncio.sleep(0.1)
    elapsed += 100

    while elapsed < timeout_ms:
        response = await call_rhino_func("/command/prompt", "GET")
        current_prompt = response.get("data", {}).get("prompt", "Command")

        # If prompt has changed from previous, track stability
        if current_prompt != previous_prompt:
            if current_prompt == last_prompt:
                stable_count += 1
                if stable_count >= stable_count_required:
                    return response
            else:
                last_prompt = current_prompt
                last_response = response
                stable_count = 1

        await asyncio.sleep(poll_interval_ms / 1000)
        elapsed += poll_interval_ms

    # Timeout - return whatever we have (might be the changed prompt even if not fully stable)
    if last_response is not None:
        return last_response

    # Fall back to final read
    return await call_rhino_func("/command/prompt", "GET")


# Sent to every MCP client at initialize (Claude chat, Cowork, Claude Code, Codex),
# so it is the one place guidance reaches every app without a plugin or a hook.
# Keep it short and client-neutral: skills may not be installed, and slash-command
# syntax differs between apps.
SERVER_INSTRUCTIONS = (
    "Rook connects AI to Rhino 3D and Grasshopper for geometry creation, "
    "parametric modeling, and scene queries. "
    "Call rhino_ping to verify the connection — it should return pong. "
    "When multiple Rhino windows are open, call rhino_instances or rhino_sessions and "
    "pass session='rhino-<pid>' on each Rhino/Grasshopper tool call so concurrent chats "
    "stay isolated. "
    "If all tools suddenly hang, a modal dialog is blocking Rhino's UI thread. "
    "Only the user can dismiss it by switching to the Rhino window.\n\n"
    "Some Rook tools may be hidden by the active tool profile: find one with "
    "rook_tools_search, read its schema with rook_tools_read, and call it with "
    "rook_tools_call.\n\n"
    "Grasshopper work, when Rook's skills are installed, is routed by need. For a "
    "clear, bounded build or change, use the execute-grasshopper skill directly: "
    "admit the live document with a fresh snapshot, resolve exact components and "
    "ports, mutate only execution-owned state, and verify. For an ambiguous or "
    "open-ended brief, use the read-only design-grasshopper skill and stop for the "
    "user's material decisions. The read-only plan-grasshopper skill is optional, "
    "for large, destructive, cross-session, preservation-sensitive, or high-risk "
    "work. Skills do not invoke the next stage automatically. The twisted-column "
    "skill builds parametric columns.\n\n"
    "Chirp components are LLM-powered Grasshopper components. chirp_create "
    "requires a category: planner, interpreter, critic, narrator, classifier, "
    "gate, or editor. The Correction input pin and the Reasoning output pin are "
    "added to every component automatically; do not include them in pins_in or "
    "pins_out. Use the chirp skill for a single component and the chirp-cascade "
    "skill for a multi-component workflow."
)

mcp = Server("rook", instructions=SERVER_INSTRUCTIONS)


async def _all_tool_schemas() -> list[Tool]:
    """Raw tool schemas before deprecated gates, lifecycle admission, or profiles."""
    return [
        *build_builtin_tool_schemas(),
        *build_mcp_capability_gateway_tools(),
        *collect_extracted_schemas(),
    ]


async def _all_live_tools() -> list[Tool]:
    """Deprecated-gated, lifecycle-admitted, unprofiled tool surface."""
    all_tools = await _all_tool_schemas()
    if not _interactive_command_learning_enabled():
        all_tools = [
            tool
            for tool in all_tools
            if tool.name not in _DEPRECATED_INTERACTIVE_COMMAND_TOOLS
        ]
    shared_client = targeting.is_shared_client_mode()
    admitted = [
        tool
        for tool in all_tools
        if resolve_contained_tool(tool.name) is None
        and not (shared_client and tool.name in targeting.SHARED_CLIENT_HIDDEN_TOOLS)
    ]
    gh_panel_locked = _panel_gh_custody_active()
    session_panel_locked = targeting.is_panel_schema_suppressed()
    return [
        tool.model_copy(
            update={
                "inputSchema": targeting.augment_session_input_schema(
                    tool.name,
                    augment_gh_input_schema(
                        tool.name,
                        tool.inputSchema,
                        panel_locked=gh_panel_locked,
                    ),
                    panel_locked=session_panel_locked,
                )
            }
        )
        for tool in admitted
    ]


@mcp.list_tools()
async def list_tools() -> list[Tool]:
    """List tools for the active MCP profile (a projection over the unprofiled source)."""
    return filter_tools(await _all_live_tools(), resolve_profile(os.environ))


def _record_observation(
    tool_name: str,
    arguments: dict | None,
    result: dict,
    duration_ms: float,
    injection_meta: dict | None,
) -> None:
    """Build an Observation from call context and record to MetricsStore.

    Must never raise — all exceptions are caught and logged.

    PR-3: results marked `_is_handoff=True` (gh_execute_intent routing
    corrections) are skipped entirely — they are not execution failures
    and must not inflate per-tool failure counts / success rates, nor land
    as substrate observations (they're routing redirects, not routed
    executions). One top-of-function gate covers both paths. The sentinel
    is popped elsewhere before serialization; this check is a defensive read.
    """
    if isinstance(result, dict) and result.get("_is_handoff"):
        return

    try:
        from .learning.metrics_store import Observation, get_metrics_store

        args = arguments or {}
        success = result.get("success", False)
        data = result.get("data")

        # Determine knowledge_injected — either via universal injector OR
        # tools that handle knowledge internally (gh_execute_intent, rhino_execute_intent,
        # and the 4 wrapper tools which add gotchas directly).
        knowledge_injected = injection_meta is not None
        if not knowledge_injected and isinstance(data, dict):
            knowledge_injected = bool(
                data.get("knowledge_used")       # gh_execute_intent sets this
                or data.get("gotchas")            # wrapper tools add gotchas
                or data.get("knowledge_hint")     # universal injector
                or data.get("reasoning_trace")    # rhino_execute_intent uses knowledge
            )
        knowledge_hint = ""
        if isinstance(data, dict):
            knowledge_hint = data.get("knowledge_hint", "") or data.get("workflow_hint", "")

        # Extract gotchas from result data (wrapper tools add these)
        gotchas_provided = []
        if isinstance(data, dict):
            gotchas_provided = data.get("gotchas") or []

        # Correction detected
        correction_detected = False
        if isinstance(data, dict):
            correction_detected = data.get("correction_detected", False)

        # Attempt number — check failure tracker dicts
        attempt_number = 1
        intent = args.get("intent", "")
        if intent:
            normalized = intent.strip().lower()
            if normalized in _gh_intent_failures:
                attempt_number = 2

        # Phase
        phase = get_phase_tracker().current_phase().value

        # Metrics extra (stashed by gh_execute_intent) — read-only, cleaned up in call_tool()
        metrics_extra = result.get("_metrics_extra", None) or {}

        obs = Observation(
            tool_name=tool_name,
            success=success,
            duration_ms=duration_ms,
            knowledge_injected=knowledge_injected,
            knowledge_hint=knowledge_hint[:80] if knowledge_hint else "",
            gotchas_provided=gotchas_provided[:3],
            correction_detected=correction_detected,
            attempt_number=attempt_number,
            phase=phase,
            timestamp=datetime.now(timezone.utc).isoformat(),
            intent=metrics_extra.get("intent", intent),
            dspy_confidence=metrics_extra.get("dspy_confidence", 0.0),
            components_created=metrics_extra.get("components_created", 0),
            error_message=str(data)[:100] if not success and data else "",
            origin=_dispatch_origin.get(),
        )

        get_metrics_store().record(obs)
    except Exception as e:
        logger.warning(f"Metrics capture skipped for {tool_name}: {e}")

    # Substrate-observation persistence (MCP-direct capture). Independently
    # best-effort — runs outside the metrics try/except so a metrics failure
    # does not silently drop substrate telemetry. Handoff results were
    # already filtered at the top-of-function gate above; no re-check needed.
    try:
        if isinstance(result, dict):
            from .agent.substrate_analytics import (
                _compact_error as _substrate_compact_error,
                extract_substrate_observation,
                persist_substrate_observation,
            )
            substrate_obs = extract_substrate_observation(tool_name, result)
            if substrate_obs is not None:
                persist_substrate_observation(
                    substrate_obs,
                    error=_substrate_compact_error(result),
                )
    except Exception as substrate_exc:
        logger.debug(
            f"Substrate persistence skipped for {tool_name}: {substrate_exc}"
        )


# =============================================================================
# Agent system handlers
# =============================================================================

async def _handle_spawn_agent(arguments: dict) -> dict:
    """Handle the spawn_agent MCP tool call.

    Runs the agent as a background asyncio.Task so the MCP server stays
    responsive. Returns the agent_id immediately; use agent_status to poll.
    """
    denial = deny_if_contained("spawn_agent", DispatchOrigin.INTERNAL_HANDLER)
    if denial is not None:
        return {"success": False, "data": denial}
    import asyncio
    import uuid
    try:
        from .agent.spawn import run_task, SpawnResult
        from .agent.tool_registry import build_catalog_from_mcp_tools, save_catalog_to_cache, get_catalog_cache_path

        prompt = arguments.get("prompt", "")
        if not prompt:
            return {"success": False, "data": "Missing required 'prompt' parameter"}

        tool_groups = arguments.get("tool_groups")
        model = arguments.get("model", "")
        max_turns = arguments.get("max_turns", 30)
        max_input_tokens = arguments.get("max_input_tokens", 500_000)
        workspace_assets = arguments.get("workspace_assets")
        guardian_enabled = arguments.get("guardian_enabled", True)

        # Resolve model and/or api_base from profiles.
        # Always resolve api_base so explicit model overrides (e.g.,
        # model="openai/lmstudio-model") can reach local servers.
        api_base = None
        try:
            from .agent.model_profiles import get_models, api_base_for_model
            model_set = get_models()
            if not model:
                model = model_set.worker
            api_base = api_base_for_model(model, model_set.api_base)
        except Exception:
            pass

        # Evict oldest entries if needed
        _cleanup_agent_history()

        # Build catalog from current MCP tools, excluding agent management tools
        all_mcp_tools = await list_tools()
        catalog = build_catalog_from_mcp_tools(all_mcp_tools)
        catalog = {k: v for k, v in catalog.items() if k not in _AGENT_MANAGEMENT_TOOLS}

        # Cache for autonomous spawn (when catalog=None in run_task)
        save_catalog_to_cache(catalog, get_catalog_cache_path())

        agent_id = uuid.uuid4().hex[:8]
        _active_agents[agent_id] = {"status": "running", "prompt": prompt[:200]}

        def _on_agent_created(tid: str, agent) -> None:
            _active_agents[tid]["agent"] = agent

        async def _run_agent():
            try:
                spawn_result = await run_task(
                    prompt,
                    model=model or "",
                    api_base=api_base,
                    max_turns=max_turns,
                    max_input_tokens=max_input_tokens,
                    preload_groups=tool_groups,
                    workspace_assets=workspace_assets,
                    task_id=agent_id,
                    catalog=catalog,
                    on_agent_created=_on_agent_created,
                    guardian_enabled=guardian_enabled,
                )
                _agent_results[agent_id] = spawn_result
                _active_agents[agent_id]["status"] = spawn_result.status
            except Exception as e:
                _active_agents[agent_id]["status"] = "error"
                _active_agents[agent_id]["error"] = str(e)

        task = asyncio.create_task(_run_agent())
        _active_agents[agent_id]["task"] = task

        return {
            "success": True,
            "data": {
                "agent_id": agent_id,
                "status": "running",
                "message": "Agent spawned. Use agent_status to check progress.",
            },
        }

    except ImportError as e:
        return {"success": False, "data": f"Agent system not available: {e}"}
    except Exception as e:
        return {"success": False, "data": f"spawn_agent error: {e}"}


async def _handle_plan_and_execute(arguments: dict) -> dict:
    """Handle the plan_and_execute MCP tool call.

    Runs planner + workers as a background asyncio.Task. Returns plan_id
    immediately; use agent_status to poll for completion.
    """
    denial = deny_if_contained("plan_and_execute", DispatchOrigin.INTERNAL_HANDLER)
    if denial is not None:
        return {"success": False, "data": denial}
    import asyncio
    import uuid
    try:
        from .agent.planner import Planner, PlannerConfig
        from .agent.tool_registry import build_catalog_from_mcp_tools, save_catalog_to_cache, get_catalog_cache_path

        request = arguments.get("request", "")
        if not request:
            return {"success": False, "data": "Missing required 'request' parameter"}

        auto_approve = arguments.get("auto_approve", True)
        planner_model = arguments.get("planner_model", "")
        worker_model = arguments.get("worker_model", "")

        config_kwargs = {}
        if planner_model:
            config_kwargs["planner_model"] = planner_model
        if worker_model:
            config_kwargs["worker_model"] = worker_model

        # Evict oldest entries if needed
        _cleanup_agent_history()

        # Build catalog, excluding agent management tools
        all_mcp_tools = await list_tools()
        catalog = build_catalog_from_mcp_tools(all_mcp_tools)
        catalog = {k: v for k, v in catalog.items() if k not in _AGENT_MANAGEMENT_TOOLS}

        # Cache for autonomous spawn (when catalog=None in run_task)
        save_catalog_to_cache(catalog, get_catalog_cache_path())

        plan_id = f"plan_{uuid.uuid4().hex[:8]}"
        _active_agents[plan_id] = {"status": "running", "prompt": request[:200]}

        def _on_worker_created(tid, agent):
            """Register child worker agents so agent_status/agent_answer can reach them."""
            _active_agents[tid] = {
                "status": "running",
                "agent": agent,
                "prompt": "",
                "parent": plan_id,
            }

        async def _run_planner():
            try:
                config = PlannerConfig.from_env(**config_kwargs)
                planner = Planner(config, catalog=catalog)
                plan_result = await planner.run(
                    request,
                    auto_approve=auto_approve,
                    on_agent_created=_on_worker_created,
                )
                _agent_results[plan_id] = plan_result
                _active_agents[plan_id]["status"] = plan_result.status

                # Transition child workers to their final status and store results
                for tr in getattr(plan_result, "task_results", []):
                    tid = getattr(tr, "task_id", None)
                    if tid and tid in _active_agents:
                        _active_agents[tid]["status"] = getattr(tr, "status", "completed")
                        _agent_results[tid] = tr
            except Exception as e:
                _active_agents[plan_id]["status"] = "error"
                _active_agents[plan_id]["error"] = str(e)

        task = asyncio.create_task(_run_planner())
        _active_agents[plan_id]["task"] = task

        return {
            "success": True,
            "data": {
                "plan_id": plan_id,
                "status": "running",
                "message": "Planner spawned. Use agent_status to check progress.",
            },
        }

    except ImportError as e:
        return {"success": False, "data": f"Agent system not available: {e}"}
    except Exception as e:
        return {"success": False, "data": f"plan_and_execute error: {e}"}


def _handle_agent_status(arguments: dict) -> dict:
    """Handle the agent_status MCP tool call."""
    agent_id = arguments.get("agent_id")

    if agent_id:
        if agent_id in _active_agents:
            info = _active_agents[agent_id]
            result_data = None
            if agent_id in _agent_results:
                r = _agent_results[agent_id]
                metrics = getattr(r, "metrics", {})
                tools_called = getattr(r, "tools_called", []) or []
                # Full tool log for orchestrator visibility (last 30 entries)
                tool_log = [
                    {"tool": t.get("tool", ""), "success": t.get("success", False), "error": t.get("error", "")}
                    for t in tools_called[-30:]
                ]
                result_data = {
                    "status": getattr(r, "status", "?"),
                    "cost_usd": metrics.get("cost_usd", 0) if isinstance(metrics, dict) else 0,
                    "summary": (getattr(r, "summary", "") or "")[:500],
                    "tools_called_count": len(tools_called),
                    "tool_log": tool_log,
                    "errors": (getattr(r, "errors", []) or [])[:5],
                    "guardian_report": getattr(r, "guardian_report", {}) or {},
                    "created_ids": getattr(r, "created_ids", []),
                }

            # Check live agent for pending question
            agent_obj = info.get("agent")
            pending_question = None
            if agent_obj is not None and hasattr(agent_obj, "pending_ask"):
                pending_question = agent_obj.pending_ask

            return {
                "success": True,
                "data": {
                    "agent_id": agent_id,
                    "status": info.get("status", "unknown"),
                    "prompt": info.get("prompt", ""),
                    "result": result_data,
                    "pending_question": pending_question,
                },
            }
        else:
            return {"success": False, "data": f"Unknown agent_id: {agent_id}"}
    else:
        agents = []
        for aid, info in _active_agents.items():
            # Check live agent for pending question
            agent_obj = info.get("agent")
            pending = None
            if agent_obj and hasattr(agent_obj, "pending_ask"):
                pending = agent_obj.pending_ask
            agents.append({
                "agent_id": aid,
                "status": info.get("status", "unknown"),
                "prompt": info.get("prompt", "")[:80],
                "parent": info.get("parent"),
                "pending_question": pending,
            })
        return {
            "success": True,
            "data": {
                "count": len(agents),
                "agents": agents,
            },
        }


def _handle_agent_abort(arguments: dict) -> dict:
    """Handle the agent_abort MCP tool call."""
    agent_id = arguments.get("agent_id", "")

    if not agent_id:
        return {"success": False, "data": "Missing required 'agent_id' parameter"}

    if agent_id not in _active_agents:
        return {"success": False, "data": f"Unknown agent_id: {agent_id}"}

    info = _active_agents[agent_id]
    agent = info.get("agent")

    if agent and hasattr(agent, "abort"):
        agent.abort()
        info["status"] = "aborting"
        return {
            "success": True,
            "data": {"agent_id": agent_id, "status": "aborting"},
        }
    else:
        info["status"] = "aborted"
        return {
            "success": True,
            "data": {
                "agent_id": agent_id,
                "status": "aborted",
                "note": "Agent reference not available; marked as aborted.",
            },
        }


def _handle_agent_answer(arguments: dict) -> dict:
    """Handle the agent_answer MCP tool call."""
    agent_id = arguments.get("agent_id", "")
    answer = arguments.get("answer", "")

    if not agent_id or not answer:
        return {"success": False, "data": "Missing required parameters (agent_id, answer)"}

    if agent_id not in _active_agents:
        return {"success": False, "data": f"Unknown agent_id: {agent_id}"}

    agent_obj = _active_agents[agent_id].get("agent")
    if not agent_obj or not hasattr(agent_obj, "resolve_ask"):
        return {"success": False, "data": "Agent does not support ask/answer"}

    if agent_obj.resolve_ask(answer):
        return {"success": True, "data": {"message": "Answer delivered", "agent_id": agent_id}}

    return {"success": False, "data": "Agent has no pending question"}


def _encode_vision_artifact_id(aid: Any) -> tuple[str | None, dict | None]:
    """Pre-validate and URL-encode a vision artifact_id for path-param
    routes (/vision/artifacts/{id}, .../{id}/approve, etc.).

    Returns ``(encoded, None)`` on success or ``(None, error_dict)`` on
    rejection — callers early-return the error as the tool result.

    Why a pre-HTTP check: cpp-httplib decodes URL-encoded characters
    BEFORE route matching (``detail::decode_url`` called on the path
    at ``vendor/httplib/httplib.h`` line 6390). So ``bad%2Fsegment``
    arrives as ``bad/segment`` when the ``([^/]+)`` matcher runs,
    fails to match, and falls through to a generic 404 — no
    ``X-Rook-Vision-Op`` header, no managed JSON envelope. ``quote()``
    alone is not sufficient; the caller can still smuggle a literal
    ``/`` or ``\\`` in and get the same misroute after native
    decoding. Guarding here keeps the contract: any malformed
    artifact_id returns a structured Rook envelope.

    The managed ``RequireArtifactId`` validator is still the GUID-
    format authority — anything that survives this pre-check is
    URL-encoded and shipped off to native, and anything non-GUID
    comes back as "not a valid GUID" from managed.
    """
    from urllib.parse import quote as _quote

    if not isinstance(aid, str) or not aid:
        return None, {
            "success": False,
            "data": "artifact_id must be a non-empty string.",
        }
    if "/" in aid or "\\" in aid:
        return None, {
            "success": False,
            "data": (
                f"artifact_id must not contain '/' or '\\\\' "
                f"(got: {aid!r}). Supply a canonical GUID — e.g. "
                "12345678-1234-1234-1234-123456789abc."
            ),
        }
    return _quote(aid, safe=""), None


def _encode_video_job_id(jid: Any) -> tuple[str | None, dict | None]:
    """Pre-validate and URL-encode a video job_id for path-param routes
    (/vision/video/jobs/{job_id}, .../{job_id}/cancel, .../{job_id}/result).

    Same posture as ``_encode_vision_artifact_id``: native cpp-httplib
    decodes URL-encoded characters BEFORE route matching, so a literal
    slash in job_id misroutes to a generic 404 with no managed envelope.
    Reject slash/backslash here so the structured Rook envelope returns
    instead. Managed ``VideoOpHandler.TryParseJobId`` is the GUID-format
    authority — anything that survives this pre-check ships off to native
    URL-encoded.

    Duplicated rather than refactored across both modules (server +
    tool_dispatcher) so V4's diff stays scoped. The
    ``_encode_*`` rename to a generic ``_encode_path_id`` is a
    mechanical follow-up.
    """
    from urllib.parse import quote as _quote

    if not isinstance(jid, str) or not jid:
        return None, {
            "success": False,
            "data": "job_id must be a non-empty string.",
        }
    if "/" in jid or "\\" in jid:
        return None, {
            "success": False,
            "data": (
                f"job_id must not contain '/' or '\\\\' "
                f"(got: {jid!r}). Supply a canonical GUID — e.g. "
                "12345678-1234-1234-1234-123456789abc."
            ),
        }
    return _quote(jid, safe=""), None


def _encode_reconstruction_job_id(jid: Any) -> tuple[str | None, dict | None]:
    """Pre-validate and URL-encode reconstruction job_id path params."""
    from urllib.parse import quote as _quote

    if not isinstance(jid, str) or not jid:
        return None, {
            "success": False,
            "data": "job_id must be a non-empty string.",
        }
    if "/" in jid or "\\" in jid:
        return None, {
            "success": False,
            "data": (
                f"job_id must not contain '/' or '\\\\' "
                f"(got: {jid!r}). Supply a canonical GUID — e.g. "
                "12345678-1234-1234-1234-123456789abc."
            ),
        }
    return _quote(jid, safe=""), None


def _validate_gh_batch_component_info_arguments(
    arguments: dict,
) -> tuple[str, list[str], dict]:
    """Admit exactly one JSON selector family without resolving its identities."""
    has_names = "names" in arguments
    has_guids = "guids" in arguments
    if has_names == has_guids:
        raise ValueError("exactly one of names or guids is required")
    kind = "name" if has_names else "guid"
    key = "names" if has_names else "guids"
    values = arguments[key]
    if type(values) is not list or not values:
        raise ValueError(f"{key} must be a nonempty array")
    if any(type(value) is not str for value in values):
        raise ValueError(f"{key} items must be strings")
    return kind, list(values), {key: list(values)}


def _project_gh_batch_component_info_result(
    selector_kind: str, selectors: list[str], result: dict
) -> dict:
    """Validate one ordered managed batch and add legacy name summaries."""
    malformed = {"success": False, "data": "Malformed gh_batch_component_info response"}
    if type(result) is not dict or type(result.get("success")) is not bool:
        return malformed
    if not result["success"]:
        return result

    data = result.get("data")
    # A document-locked target stamps its ghDocumentId on every answer; custody reads it later.
    if type(data) is not dict or set(data) - {"ghDocumentId"} != {"count", "errors", "results"}:
        return malformed
    if "ghDocumentId" in data and not _is_canonical_lower_guid(data["ghDocumentId"]):
        return malformed
    count = data["count"]
    errors = data["errors"]
    results = data["results"]
    if (
        type(count) is not int
        or type(errors) is not int
        or type(results) is not list
        or count != len(results)
        or count != len(selectors)
    ):
        return malformed

    proxy_fields = {
        "guid", "name", "nickName", "description", "category", "subCategory", "sourceKind"
    }
    compiled_provenance = {
        "libraryGuid", "libraryName", "libraryVersion", "assemblyFullName",
        "assemblyVersion", "assemblyLocation",
    }
    user_provenance = {"path", "contentByteLength", "contentSha256"}
    implementation_fields = {
        "baseGuid", "componentGuid", "runtimeType", "runtimeAssemblyName",
        "runtimeAssemblyVersion", "runtimeAssemblyLocation",
    }

    def valid_proxy(item: dict) -> bool:
        if not _is_canonical_lower_guid(item.get("guid")) or type(item.get("name")) is not str:
            return False
        if item.get("sourceKind") not in {"compiled", "user_object"}:
            return False
        return all(
            type(item.get(key)) is str or item.get(key) is None
            for key in {"nickName", "description", "category", "subCategory"}
        )

    def valid_provenance(item: dict) -> bool:
        provenance = item.get("provenance")
        if type(provenance) is not dict:
            return False
        if item["sourceKind"] == "compiled":
            return (
                set(provenance) == compiled_provenance
                and _is_canonical_lower_guid(provenance.get("libraryGuid"))
                and all(
                    type(provenance.get(key)) is str or provenance.get(key) is None
                    for key in compiled_provenance - {"libraryGuid"}
                )
            )
        length = provenance.get("contentByteLength")
        digest = provenance.get("contentSha256")
        return (
            set(provenance) == user_provenance
            and type(provenance.get("path")) is str
            and (length is None or (type(length) is int and length >= 0))
            and (
                digest is None
                or (
                    type(digest) is str
                    and len(digest) == 64
                    and all(char in "0123456789ABCDEF" for char in digest)
                )
            )
            and ((length is None) == (digest is None))
        )

    def valid_implementation(item: dict) -> bool:
        implementation = item.get("implementation")
        if type(implementation) is not dict or set(implementation) != implementation_fields:
            return False
        base_guid = implementation.get("baseGuid")
        if item["sourceKind"] == "compiled":
            if base_guid is not None:
                return False
        elif not _is_canonical_lower_guid(base_guid):
            return False
        if not _is_canonical_lower_guid(implementation.get("componentGuid")):
            return False
        if type(implementation.get("runtimeType")) is not str:
            return False
        return all(
            type(implementation.get(key)) is str or implementation.get(key) is None
            for key in {
                "runtimeAssemblyName", "runtimeAssemblyVersion", "runtimeAssemblyLocation"
            }
        )

    def valid_candidate(candidate: Any) -> bool:
        return _valid_gh_component_candidate(candidate, "ambiguity")

    non_success = 0
    for expected, item in zip(selectors, results):
        if type(item) is not dict:
            return malformed
        selector = item.get("selector")
        if (
            type(selector) is not dict
            or set(selector) != {"kind", "value"}
            or selector.get("kind") != selector_kind
            or selector.get("value") != expected
        ):
            return malformed
        status = item.get("status")
        if status == "invalid_guid" and selector_kind != "guid":
            return malformed
        if status == "success":
            expected_keys = {"selector", "status", "provenance", "implementation", "params"} | proxy_fields
            if (
                set(item) != expected_keys
                or not valid_proxy(item)
                or not valid_provenance(item)
                or not valid_implementation(item)
                or (item["params"] is not None and type(item["params"]) is not dict)
            ):
                return malformed
            continue

        non_success += 1
        error = item.get("error")
        if status == "invalid_guid":
            if set(item) != {"selector", "status", "error"} or error != "invalid_guid":
                return malformed
        elif status == "not_found":
            expected_keys = {"selector", "status", "error"}
            if selector_kind == "guid":
                expected_keys.add("guid")
            if (
                set(item) != expected_keys
                or error != "component_not_found"
                or (selector_kind == "guid" and not _is_canonical_lower_guid(item.get("guid")))
            ):
                return malformed
        elif status == "ambiguous_name":
            candidates = item.get("candidates")
            if (
                selector_kind != "name"
                or set(item) != {"selector", "status", "candidates"}
                or type(candidates) is not list
                or len(candidates) < 2
                or not all(valid_candidate(candidate) for candidate in candidates)
            ):
                return malformed
        elif status == "projection_failure":
            if error == "proxy_projection_failed":
                if not ({"selector", "status", "error"} <= set(item)):
                    return malformed
                if set(item) - {"selector", "status", "error", "guid"}:
                    return malformed
                if "guid" in item and not _is_canonical_lower_guid(item["guid"]):
                    return malformed
            elif error == "provenance_projection_failed":
                if set(item) != {"selector", "status", "error"} | proxy_fields or not valid_proxy(item):
                    return malformed
            elif error == "implementation_projection_failed":
                if (
                    set(item) != {"selector", "status", "error", "provenance"} | proxy_fields
                    or not valid_proxy(item)
                    or not valid_provenance(item)
                ):
                    return malformed
            else:
                return malformed
        elif status == "instantiation_failure":
            if (
                error != "component_instantiation_failed"
                or set(item) != {"selector", "status", "error", "provenance"} | proxy_fields
                or not valid_proxy(item)
                or not valid_provenance(item)
            ):
                return malformed
        else:
            return malformed

    if errors != non_success:
        return malformed

    projected = dict(data)
    if selector_kind == "name":
        projected["resolved"] = {
            item["selector"]["value"]: item["guid"]
            for item in results
            if item["status"] == "success"
        }
        projected["unresolved"] = [
            item["selector"]["value"]
            for item in results
            if item["status"] != "success"
        ]
    return {"success": True, "data": projected}


async def _execute_chirp_create(
    arguments: dict[str, Any],
    port: int | None,
) -> tuple[dict[str, Any], bool, bool]:
    """Run Chirp generation and script creation without recording or metrics."""

    terminal_chirp_failure = False
    signature = arguments.get("signature")
    category = arguments.get("category")
    chirp_name = arguments.get("name")
    chirp_model = arguments.get("model")
    deterministic_code = arguments.get("deterministic_code")
    deterministic_only = bool(arguments.get("deterministic_only"))
    cx = arguments.get("x", 200)
    cy = arguments.get("y", 200)

    if not arguments.get("pins_in") or not arguments.get("pins_out") or not signature:
        return (
            {"success": False, "data": "Missing required parameters: pins_in, pins_out, signature"},
            terminal_chirp_failure,
            deterministic_only,
        )
    if not category:
        return (
            {
                "success": False,
                "data": (
                    "Missing required parameter: category. Must be one of: "
                    "planner, interpreter, critic, narrator, classifier, gate, editor"
                ),
            },
            terminal_chirp_failure,
            deterministic_only,
        )

    context = current_gh_dispatch_context()
    if (
        context is not None
        and context.classification is GhToolClassification.MUTATION
    ):
        target_preflight = project_current_gh_document_id(
            await call_rhino("/gh/status", "GET", port=port),
            context,
        )
        if target_preflight.get("success") is not True:
            return target_preflight, terminal_chirp_failure, deterministic_only
        clear_observed_gh_document_id()

    from rook.chirp_manager import ensure_chirp_running

    chirp_status = await ensure_chirp_running(chirp_model)
    if not chirp_status["running"]:
        error_code = chirp_status.get("error_code")
        if isinstance(error_code, str):
            return (
                {
                    "success": False,
                    "data": {
                        "error": error_code,
                        "details": chirp_status["error"],
                    },
                },
                True,
                deterministic_only,
            )
        return (
            {"success": False, "data": chirp_status["error"]},
            terminal_chirp_failure,
            deterministic_only,
        )

    chirp_host = chirp_status.get("host", "127.0.0.1")
    chirp_port = chirp_status["port"]
    try:
        pin_defs_in = _normalize_gh_script_pins(
            arguments.get("pins_in", []),
            default_optional=True,
        )
        pin_defs_out = _normalize_gh_script_pins(arguments.get("pins_out", []))
        chirp_payload = {
            "pins_in": _gh_script_pin_defs_to_signature_strings(pin_defs_in),
            "pins_out": _gh_script_pin_defs_to_signature_strings(pin_defs_out),
            "signature": signature,
            "category": category,
            "port": chirp_port,
        }
        if chirp_name:
            chirp_payload["name"] = chirp_name
        if "model" in arguments:
            chirp_payload["model"] = chirp_model
        if deterministic_code:
            chirp_payload["deterministic_code"] = deterministic_code
        if deterministic_only:
            chirp_payload["deterministic_only"] = True

        async with httpx.AsyncClient(timeout=httpx.Timeout(10.0)) as chirp_client:
            chirp_resp = await chirp_client.post(
                f"http://{chirp_host}:{chirp_port}/chirp/create",
                json=chirp_payload,
            )
            if chirp_resp.status_code != 200:
                error_data = chirp_resp.json()
                error_code = error_data.get("error")
                if isinstance(error_code, str) and error_code.startswith("vertex_"):
                    return (
                        {
                            "success": False,
                            "data": {
                                "error": error_code,
                                "details": error_data.get("details", chirp_resp.text),
                            },
                        },
                        True,
                        deterministic_only,
                    )
                return (
                    {
                        "success": False,
                        "data": (
                            "Chirp script generation failed: "
                            f"{error_data.get('details', chirp_resp.text)}"
                        ),
                    },
                    terminal_chirp_failure,
                    deterministic_only,
                )

            chirp_result = chirp_resp.json()
            script = chirp_result["script"]
            chirp_pin_defs_in = _normalize_gh_script_pins(
                chirp_result.get("pins_in", []),
                default_optional=True,
            )
            chirp_pin_defs_out = _normalize_gh_script_pins(
                chirp_result.get("pins_out", [])
            )
            chirp_pin_defs_in = _merge_gh_script_pin_metadata(
                chirp_pin_defs_in,
                pin_defs_in,
            )
            chirp_pin_defs_out = _merge_gh_script_pin_metadata(
                chirp_pin_defs_out,
                pin_defs_out,
            )
            if deterministic_only:
                script = _build_gh_csharp_wrapper(
                    deterministic_code or "",
                    chirp_pin_defs_in,
                    chirp_pin_defs_out,
                )

            display_name = chirp_result.get("name") or chirp_name
            result = await _execute_gh_create_script(
                "csharp",
                {
                    "code": script,
                    "name": display_name,
                    "pins_in": chirp_pin_defs_in,
                    "pins_out": chirp_pin_defs_out,
                    "x": cx,
                    "y": cy,
                },
                port,
                tool_name="chirp_create",
                defer_verification=not deterministic_only,
            )
            data = result.get("data") if isinstance(result, dict) else None
            if result.get("success") is True and isinstance(data, dict):
                data["signature"] = signature
                data["category"] = chirp_result.get("category", category)
                data.setdefault("verification_deferred", False)
                data.setdefault("solve_scheduled", None)
                component_errors = data.pop("compilation_errors", None)
                data.pop("message", None)
                if component_errors:
                    data["component_errors"] = component_errors
                    data["warning"] = "Component placed but has component errors"
                    result = {"success": True, "data": data}
            return result, terminal_chirp_failure, deterministic_only
    except Exception as exc:
        return (
            {"success": False, "data": f"chirp_create failed: {str(exc)}"},
            terminal_chirp_failure,
            deterministic_only,
        )


async def _dispatch_gh2_live(
    endpoint: str,
    method: str,
    arguments: dict[str, Any],
    *,
    port: int | None = None,
) -> dict[str, Any]:
    """Host-gate and forward live Grasshopper 2 requests to Rhino 9+ /gh2/* endpoints."""
    from .bridge import preflight_gh2_target

    err_result, host_gen, selected_port, selected_instance = preflight_gh2_target(endpoint=endpoint, port=port)
    if err_result is not None:
        return err_result

    payload = dict(arguments) if arguments else {}
    if host_gen and "host_generation_id" not in payload:
        payload["host_generation_id"] = host_gen

    timeout_ms = payload.get("timeout_ms")
    if isinstance(timeout_ms, (int, float)) and not isinstance(timeout_ms, bool):
        clamped_ms = min(105_000.0, max(100.0, float(timeout_ms)))
        http_timeout: float = max(30.0, clamped_ms / 1000.0 + 15.0)
    else:
        http_timeout = 45.0

    return await call_rhino(
        endpoint,
        method,
        payload,
        port=selected_port,
        timeout=http_timeout,
        verified_instance=selected_instance,
    )


_ROUTED_DISPATCH_TARGET: ContextVar[tuple[int | None, dict[str, Any] | None, list[dict[str, Any]] | None]] = ContextVar(
    "_ROUTED_DISPATCH_TARGET",
    default=(None, None, None),
)


# Native graph sequences restart per document. Scope only the tools that use
# the Python mirror, including cached reads of projected relationship facts.
_SCENE_MIRROR_TOOLS = {
    "scene_stats", "scene_context", "scene_exact_neighbors", "scene_refine_containment",
    "scene_project_bim_relationships", "scene_project_relationship_facts",
    "scene_semantic_relationships", "scene_relationship_evidence",
    "scene_object_semantic_context", "scene_bim_facts", "rookbim_export_preset_to_rhino",
}


async def _call_tool_dispatch_with_gh_context(
    name: str,
    arguments: dict[str, Any],
    *,
    context: GhDispatchContext | None,
    routed_port: int | None = None,
    verified_instance: dict[str, Any] | None = None,
    discovered_instances: list[dict[str, Any]] | None = None,
) -> dict[str, Any]:
    scene_scope = nullcontext()
    if routed_port is not None and name in _SCENE_MIRROR_TOOLS:
        from .scene.scene_graph import scene_document_scope

        document = await call_rhino("/document", "GET", port=routed_port)
        if not document.get("success"):
            return document
        info = document.get("data")
        if not isinstance(info, dict):
            return {"success": False, "data": {"error": "scene_document_identity_unavailable"}}
        generation = info.get("hostGenerationId")
        serial = info.get("documentSerialNumber")
        if not isinstance(generation, str) or not generation or type(serial) is not int or serial <= 0:
            return {"success": False, "data": {"error": "scene_document_identity_unavailable"}}
        expected = (verified_instance or {}).get("hostGenerationId")
        if expected and generation != expected:
            return {"success": False, "data": {"error": "scene_host_changed"}}
        scene_scope = scene_document_scope(generation, serial)
    token = _ROUTED_DISPATCH_TARGET.set((routed_port, verified_instance, discovered_instances))
    try:
        with gh_dispatch_scope(context), scene_scope:
            result = await _call_tool_dispatch(name, arguments)
            return project_current_gh_document_id(result, context)
    finally:
        _ROUTED_DISPATCH_TARGET.reset(token)


async def _finalize_tool_dispatch(
    name: Any,
    tool_name: str,
    arguments: dict[str, Any],
    result: dict[str, Any],
    t0: float,
    perf_counter_fn: Any,
) -> dict[str, Any]:
    """Run universal post-call hooks and strip internal dispatch sentinels."""
    get_phase_tracker().record_call(name)
    clean_knowledge_success = not _has_partial_or_unverified_result(result)
    if clean_knowledge_success and should_inject(name, result):
        result = await inject_knowledge(name, arguments, result)
        clean_knowledge_success = not _has_partial_or_unverified_result(result)

    # P2: Staleness feedback — update source knowledge on successful injection
    injection_meta = result.pop("_injection_meta", None)
    if injection_meta and result.get("success") and clean_knowledge_success:
        record_injection_success(injection_meta)

    # Metrics capture — after injection so we know if knowledge was injected
    duration_ms = (perf_counter_fn() - t0) * 1000
    _record_observation(tool_name, arguments, result, duration_ms, injection_meta)
    result.pop("_metrics_extra", None)  # Clean up internal key before serialization
    # PR-3: strip the handoff sentinel before serialization so it does
    # not leak into the caller-visible response text. `_record_observation`
    # already consumed its semantic meaning above.
    result.pop("_is_handoff", None)
    result.pop(SKIP_POST_TAIL_KEY, None)
    result.pop(TAIL_EFFECTIVE_NAME_KEY, None)
    return result


async def _call_tool_dispatch(name: str, arguments: dict[str, Any]) -> dict[str, Any]:
    """Handle tool calls."""
    denial = deny_if_contained(name, DispatchOrigin.SERVER_DISPATCH)
    if denial is not None:
        return {"success": False, "data": denial}
    import time as _time
    _t0 = _time.perf_counter()
    _tool_name = name  # Preserve original tool name — handlers may reassign `name`

    result: dict[str, Any]

    # Work on a copy to avoid mutating caller's dict (important for agent retries)
    arguments = dict(arguments) if arguments else {}
    handoff = model_facing_script_handoff(name, arguments)
    if handoff is not None:
        return handoff
    if name == "gh_canvas_zoom":
        if not any(
            arguments.get(field) is not None for field in ("zoom", "centerX", "centerY")
        ):
            return {
                "success": False,
                "data": {
                    "error": "invalid_arguments",
                    "name": name,
                    "fields": ["Provide at least one of 'zoom', 'centerX', or 'centerY'."],
                },
            }
    if name == "gh_edit":
        admission = admit_gh_edit_request(arguments)
        if admission is not None:
            return admission
    # Extract port parameter if present (for multi-instance support)
    routed_port, verified_instance, discovered_instances = _ROUTED_DISPATCH_TARGET.get()
    port = arguments.pop("port", None) if arguments else None
    effective_port = port if port is not None else routed_port

    _registered_handler = TOOL_HANDLERS.get(name)
    if _registered_handler is not None:
        _ctx = DispatchContext(
            tool_name=_tool_name,
            port=effective_port,
            call_rhino=call_rhino,
            record_gh_to_session=_record_gh_to_session,
            verified_instance=verified_instance,
            discovered_instances=discovered_instances,
        )
        result = await _registered_handler(arguments, _ctx)
        if isinstance(result, dict):
            if result.pop(SKIP_POST_TAIL_KEY, False):
                result.pop(TAIL_EFFECTIVE_NAME_KEY, None)
                return result
            if TAIL_EFFECTIVE_NAME_KEY in result:
                name = result.pop(TAIL_EFFECTIVE_NAME_KEY)
        return await _finalize_tool_dispatch(
            name, _tool_name, arguments, result, _t0, _time.perf_counter
        )

    _bridge_route = MCP_BRIDGE_ROUTES.get(name)
    if _bridge_route is not None:
        result = await dispatch_mcp_bridge_route(_bridge_route, arguments, port, call_rhino)
        return await _finalize_tool_dispatch(
            name, _tool_name, arguments, result, _t0, _time.perf_counter
        )

    match name:
        case "rhino_instances":
            result = await targeting.instances_result()

        case "openrouter_refresh_catalog":
            import asyncio as _asyncio
            from .providers import openrouter_catalog as _orc
            _rr = await _asyncio.to_thread(_orc.refresh)
            result = {
                "success": _rr.success,
                "data": {
                    "models_fetched": _rr.models_fetched,
                    "favorites_matched": _rr.favorites_matched,
                    "unknown_favorites": _rr.unknown_favorites,
                    "cache_path": _rr.cache_path,
                    "source_endpoint": _rr.source_endpoint,
                    "fetched_at": _rr.fetched_at,
                    "last_refresh_error": _rr.last_refresh_error,
                },
            }

        case "rhino_sessions":
            result = list_sessions_result()

        case "rhino_session_capabilities":
            result = await get_session_capabilities(arguments.get("session"))

        case "rhino_set_active_instance":
            result = await targeting.bind_active_instance(
                port=port,
                process_id=arguments.get("process_id") or arguments.get("processId"),
                match=arguments.get("match"),
            )

        case "rhino_get_active_instance":
            result = await targeting.get_active_instance_result()

        case "rhino_clear_active_instance":
            result = targeting.clear_active_instance_result()

        case "rhino_launch":
            timeout = arguments.get("timeout", 90)
            has_explicit_rhino_version = "rhino_version" in arguments
            raw_rhino_version = arguments.get("rhino_version", "auto")
            if not isinstance(raw_rhino_version, str) or raw_rhino_version not in ("auto", "8", "9"):
                result = _with_rhino_launch_canonical_tool({
                    "success": False,
                    "data": {
                        "code": "invalid_rhino_version",
                        "message": f"rhino_version must be 'auto', '8', or '9', got {raw_rhino_version!r}",
                        "retryable": False,
                    },
                })
            else:
                lock = targeting.get_panel_target_lock()
                matched_running: dict[str, Any] | None = None

                def _is_valid_cap(resp: Any) -> bool:
                    return (
                        isinstance(resp, dict)
                        and resp.get("success") is not False
                        and isinstance(resp.get("domains"), list)
                        and isinstance(resp.get("processId"), int)
                        and not isinstance(resp.get("processId"), bool)
                        and bool(resp.get("hostGenerationId"))
                    )

                if lock is not None:
                    try:
                        cap = await call_rhino("/capabilities")
                    except Exception:
                        cap = None
                    if (
                        _is_valid_cap(cap)
                        and cap.get("processId") == lock.process_id
                        and cap.get("hostGenerationId") == lock.host_generation_id
                        and (
                            raw_rhino_version == "auto"
                            or cap.get("rhinoMajorVersion") == int(raw_rhino_version)
                        )
                    ):
                        matched_running = cap
                    else:
                        result = _with_rhino_launch_canonical_tool({
                            "success": False,
                            "data": {
                                "code": "workbench_requires_external_scope",
                                "message": (
                                    "rhino_launch can only launch an owned workbench "
                                    "from an external MCP client when Rhino is not reachable."
                                ),
                                "retryable": False,
                            },
                        })
                        matched_running = None
                    if matched_running is not None:
                        already_data: dict[str, Any] = {
                            "status": "already_running",
                            "message": "Rhino is already running",
                            "processId": matched_running.get("processId"),
                            "hostGenerationId": matched_running.get("hostGenerationId"),
                        }
                        if matched_running.get("rhinoMajorVersion") is not None:
                            already_data["rhinoMajorVersion"] = matched_running.get("rhinoMajorVersion")
                        result = _with_rhino_launch_canonical_tool({
                            "success": True,
                            "data": already_data,
                        })
                else:
                    if raw_rhino_version == "auto":
                        try:
                            cap = await call_rhino("/capabilities")
                        except Exception:
                            cap = None
                        if _is_valid_cap(cap):
                            matched_running = cap

                    if matched_running is None:
                        target_major = int(raw_rhino_version) if raw_rhino_version in ("8", "9") else None
                        for inst in targeting.discover_instances() or []:
                            port_val = inst.get("port")
                            if not isinstance(port_val, int) or isinstance(port_val, bool):
                                continue
                            try:
                                cand_cap = await call_rhino("/capabilities", port=port_val)
                            except Exception:
                                continue
                            if not _is_valid_cap(cand_cap):
                                continue
                            if target_major is not None and cand_cap.get("rhinoMajorVersion") != target_major:
                                continue
                            inst_pid = inst.get("processId")
                            if inst_pid is not None and cand_cap.get("processId") != inst_pid:
                                continue
                            inst_gen = inst.get("hostGenerationId")
                            if inst_gen and cand_cap.get("hostGenerationId") != inst_gen:
                                continue
                            matched_running = cand_cap
                            break

                    if matched_running is not None:
                        already_data = {
                            "status": "already_running",
                            "message": "Rhino is already running",
                            "processId": matched_running.get("processId"),
                            "hostGenerationId": matched_running.get("hostGenerationId"),
                        }
                        if matched_running.get("rhinoMajorVersion") is not None:
                            already_data["rhinoMajorVersion"] = matched_running.get("rhinoMajorVersion")
                        result = _with_rhino_launch_canonical_tool({
                            "success": True,
                            "data": already_data,
                        })
                    else:
                        launch_kwargs: dict[str, Any] = {"readiness_timeout_seconds": timeout}
                        if has_explicit_rhino_version:
                            launch_kwargs["rhino_version"] = raw_rhino_version
                        result = await workbench.launch_owned_workbench(**launch_kwargs)
                        if result.get("success") and isinstance(result.get("data"), dict):
                            data = result["data"]
                            if targeting.should_auto_bind_launched_instance():
                                target = targeting.bind_single_available_instance()
                                if target is not None:
                                    data = {
                                        **data,
                                        "auto_bound": True,
                                        "active": {
                                            "port": target.port,
                                            "processId": target.process_id,
                                        },
                                    }
                                    result = {**result, "data": data}
                        result = _with_rhino_launch_canonical_tool(result)

        case "rhino_workbench_launch":
            wb_kwargs: dict[str, Any] = {
                "readiness_timeout_seconds": arguments.get("readinessTimeoutSeconds", 90),
            }
            if "rhino_version" in arguments:
                wb_kwargs["rhino_version"] = arguments["rhino_version"]
            result = await workbench.launch_owned_workbench(**wb_kwargs)

        case "rhino_workbench_list":
            result = await workbench.list_owned_workbenches()

        case "rhino_workbench_close":
            result = await workbench.close_owned_workbench(
                session=arguments.get("session"),
                graceful=arguments.get("graceful", False),
            )

        case "rhino_artifacts":
            if arguments and (arguments.get("id") or arguments.get("path")):
                result = await artifacts.get_artifact(
                    artifact_id=arguments.get("id"), path=arguments.get("path"))
            else:
                result = await artifacts.list_artifacts()

        case "rhino_artifact_register":
            result = await artifacts.register_artifact(path=arguments.get("path"))

        case "rhino_artifact_refresh":
            result = await artifacts.refresh_artifact(
                artifact_id=arguments.get("id"), path=arguments.get("path"))

        case "rhino_artifact_deregister":
            result = await artifacts.deregister_artifact(
                artifact_id=arguments.get("id"), path=arguments.get("path"))

        case "rhino_mesh2splat_export":
            result = await mesh2splat_pipeline.export_mesh2splat_capture(arguments)

        case "rhino_work_unit_register":
            result = await work_units.register_work_unit_tool(
                label=arguments.get("label"), role=arguments.get("role"),
                metadata=arguments.get("metadata"), work_unit_id=arguments.get("workUnitId"))

        case "rhino_work_unit_link_artifact":
            result = await work_units.link_artifact_tool(
                work_unit_id=arguments.get("workUnitId"), artifact_id=arguments.get("artifactId"),
                relation=arguments.get("relation"))

        case "rhino_merge_contract_record":
            result = await work_units.record_merge_contract(
                target_artifact_id=arguments.get("targetArtifactId"),
                source_artifact_ids=arguments.get("sourceArtifactIds"),
                merge_kind=arguments.get("mergeKind"), refresh_policy=arguments.get("refreshPolicy"),
                work_unit_id=arguments.get("workUnitId"))

        case "rhino_merge_contract_validate":
            result = await work_units.validate_merge_contract(contract_id=arguments.get("contractId"))

        case "rhino_work_units":
            result = await work_units.list_work_units_tool(work_unit_id=arguments.get("workUnitId"))

        case "rhino_declared_target_declare":
            result = await work_units.declared_target_declare_tool(
                intended_path=arguments.get("intendedPath"), label=arguments.get("label"),
                work_unit_id=arguments.get("workUnitId"))

        case "rhino_declared_target_promote":
            result = await work_units.declared_target_promote_tool(
                declared_target_id=arguments.get("declaredTargetId"))

        case "rhino_declared_targets":
            result = await work_units.list_declared_targets_tool(
                declared_target_id=arguments.get("declaredTargetId"))

        case "rhino_planned_contract_record":
            result = await work_units.record_planned_contract(
                target=arguments.get("target"), sources=arguments.get("sources"),
                merge_kind=arguments.get("mergeKind"), refresh_policy=arguments.get("refreshPolicy"),
                work_unit_id=arguments.get("workUnitId"))

        case "rhino_planned_contract_activate":
            result = await work_units.activate_planned_contract_tool(
                planned_contract_id=arguments.get("plannedContractId"))

        case "rhino_planned_contracts":
            result = await work_units.list_planned_contracts_tool(
                planned_contract_id=arguments.get("plannedContractId"))

        case "rhino_merge_contract_execute":
            result = await merge_execution.execute_merge_contract(
                contract_id=arguments.get("contractId"),
                session=arguments.get("session"),
                expected_merge_kind=arguments.get("expectedMergeKind"),
                dry_run=bool(arguments.get("dryRun", False)),
                call_tool=_call_tool_dispatch)

        case "rhino_execute":
            code = arguments.get("code", "") if arguments else ""
            blocking_call = _find_blocking_rhinoscriptsyntax_call(code) if isinstance(code, str) else None
            if blocking_call:
                call_name, line_no = blocking_call
                result = {
                    "success": False,
                    "data": (
                        f"Interactive Rhino input call {call_name} detected on line {line_no}. "
                        "rhino_execute must not invoke blocking rhinoscriptsyntax Get* prompts. "
                        "Use the prompt tools or rhino_command_interactive_* flow instead. "
                        "The script was NOT sent to Rhino."
                    ),
                }
            else:
                result = await call_rhino("/execute", "POST", arguments)

        case "script_library_search":
            payload = script_library.search_scripts(
                query=arguments.get("query") if arguments else None,
                source=arguments.get("source") if arguments else None,
                project_root=arguments.get("project_root") if arguments else None,
            )
            result = {"success": payload.get("success", True), "data": payload}

        case "capture_script_artifact":
            payload = script_library.capture_script_artifact(
                script_id=arguments.get("id", "") if arguments else "",
                script_source=arguments.get("script_source", "") if arguments else "",
                description=arguments.get("description", "") if arguments else "",
                domain=arguments.get("domain", "rhino") if arguments else "rhino",
                project_root=arguments.get("project_root") if arguments else None,
                observed_inputs=arguments.get("observed_inputs") if arguments else None,
                observed_output=arguments.get("observed_output") if arguments else None,
                session_id=arguments.get("session_id") if arguments else None,
                notes=arguments.get("notes") if arguments else None,
                mutation=arguments.get("mutation", "read_only") if arguments else "read_only",
            )
            result = {"success": payload.get("success", False), "data": payload}

        case "run_library_script":
            payload = await script_library.run_library_script(
                script_id=arguments.get("id", "") if arguments else "",
                source=arguments.get("source") if arguments else None,
                parameters=arguments.get("parameters", {}) if arguments else {},
                expected_mutation=arguments.get("expected_mutation", "read_only") if arguments else "read_only",
                call_rhino_func=call_rhino,
                project_root=arguments.get("project_root") if arguments else None,
            )
            result = {"success": payload.get("success", False), "data": payload}

        case "rhino_command":
            preflight_error = _preflight_rhino_command(arguments.get("command") if arguments else None)
            if preflight_error is not None:
                result = preflight_error
            else:
                result = await call_rhino("/command", "POST", arguments)

        # Geometry operations
        # Layer management
        # Advanced selection
        case "rhino_select_all":
            result = await call_rhino("/select", "POST", {"all": True})

        case "rhino_select_none":
            result = await call_rhino("/select", "POST", {"none": True})

        case "rhino_select_invert":
            result = await call_rhino("/select", "POST", {"invert": True})

        case "rhino_deselect":
            # Convert ids to deselectIds for the handler
            result = await call_rhino("/select", "POST", {"deselectIds": arguments.get("ids", []), "clear": False})

        # Measurement/analysis tools
        # Boolean operations
        case "rhino_boolean":
            # Handle difference operation with targetId/toolIds -> ids conversion
            args = dict(arguments)
            if args.get("operation") == "difference" and "targetId" in args:
                # Convert targetId + toolIds to ids array (target first, then tools)
                target_id = args.pop("targetId")
                tool_ids = args.pop("toolIds", [])
                args["ids"] = [target_id] + tool_ids
            result = await call_rhino("/boolean", "POST", args)

        # Surface creation — typed routes
        case "rhino_curve_boolean_union":
            result = await call_rhino("/curve/boolean", "POST", {**arguments, "operation": "union"})

        case "rhino_curve_boolean_difference":
            result = await call_rhino("/curve/boolean", "POST", {**arguments, "operation": "difference"})

        case "rhino_curve_boolean_intersection":
            result = await call_rhino("/curve/boolean", "POST", {**arguments, "operation": "intersection"})

        # Surface creation (via /create endpoint)
        case "rhino_extrude":
            args = dict(arguments)
            args["type"] = "EXTRUDE"
            # Multiply direction by distance to get full extrusion vector
            if "direction" in args and "distance" in args:
                direction = args["direction"]
                distance = args["distance"]
                if isinstance(direction, list) and len(direction) == 3:
                    args["direction"] = [d * distance for d in direction]
                del args["distance"]  # Remove distance since it's now baked into direction
            result = await call_rhino("/create", "POST", args)

        # Import/Export
        # Groups
        # Blocks
        # Block Modification Operations (Phase 1)
        case "rhino_block_info":
            name = arguments.get("name")
            if not name:
                result = {"success": False, "data": "Missing required parameter 'name'"}
            else:
                result = await call_rhino("/block/info", "POST", {"name": name})

        # Block Geometry Operations (Phase 2)
        # Block Instance Properties (Phase 6)
        # Block Instance Transforms (Phase 7)
        # Block Object Properties (Phase 8)
        # Block Definition Metadata (Phase 9)
        # Enhanced Block Queries (Phase 10)
        case "rhino_block_objects_detailed":
            name = arguments.get("name")
            if not name:
                result = {"success": False, "data": "Missing required parameter 'name'"}
            else:
                payload = {"name": name}
                if arguments.get("geometry"):
                    payload["geometry"] = True
                result = await call_rhino("/block/objects-detailed", "POST", payload)

        # Block Instance Operations (Phase 3)
        case "rhino_block_instances":
            name = arguments.get("name")
            depth = arguments.get("depth", 0)
            if not name:
                result = {"success": False, "data": "Missing required parameter 'name'"}
            else:
                result = await call_rhino("/block/instances", "POST", {"name": name, "depth": depth})

        # Linked Block Operations (Phase 4)
        # Block Utility Operations (Phase 5)
        case "rhino_block_nested":
            name = arguments.get("name")
            if not name:
                result = {"success": False, "data": "Missing required parameter 'name'"}
            else:
                result = await call_rhino("/block/nested", "POST", {"name": name})

        # Block Deduplication (Phase 6)
        # Annotations (via /create endpoint)
        case "rhino_text":
            args = dict(arguments)
            args["type"] = "TEXT"
            result = await call_rhino("/create", "POST", args)

        # Phase 4: Consolidated action-based tools
        case "rhino_document_ops":
            action = arguments.get("action") or arguments.get("operation")
            if action == "open":
                path = arguments.get("path")
                if not path:
                    result = {"success": False, "data": "Missing required parameter 'path' for open action"}
                else:
                    result = await call_rhino("/document/open", "POST", {"path": path})
            elif action == "undo":
                result = await call_rhino("/undo", "POST", {})
            elif action == "redo":
                result = await call_rhino("/redo", "POST", {})
            elif action == "save":
                path = arguments.get("path")
                if not path:
                    result = {"success": False, "data": "Missing required parameter 'path' for save action"}
                else:
                    payload = {"path": path}
                    if arguments.get("small"):
                        payload["small"] = True
                    result = await call_rhino("/document/save", "POST", payload)
            elif action == "save_copy":
                path = arguments.get("path")
                if not path:
                    result = {"success": False, "data": "Missing required parameter 'path' for save_copy action"}
                else:
                    result = await call_rhino("/document/save-copy", "POST", {"path": path})
            elif action == "new":
                result = await call_rhino("/document/new", "POST", {})
            elif action == "set_units":
                units = arguments.get("units")
                if not units:
                    result = {"success": False, "data": "Missing required parameter 'units' for set_units action"}
                else:
                    result = await call_rhino("/document/units", "POST", {"units": units})
            else:
                result = {"success": False, "data": f"Invalid action '{action}'. Valid actions: open, new, save, save_copy, undo, redo, set_units"}

        case "rhino_curve_ops":
            action = arguments.get("action")
            if action == "join":
                ids = arguments.get("ids")
                if not ids:
                    result = {"success": False, "data": "Missing required parameter 'ids' for join action"}
                else:
                    result = await call_rhino("/curve/join", "POST", {"ids": ids})
            elif action == "explode":
                curve_id = arguments.get("id")
                if not curve_id:
                    result = {"success": False, "data": "Missing required parameter 'id' for explode action"}
                else:
                    result = await call_rhino("/curve/explode", "POST", {"id": curve_id})
            elif action == "divide":
                curve_id = arguments.get("id")
                count = arguments.get("count")
                if not curve_id or not count:
                    result = {"success": False, "data": "Missing required parameters 'id' and 'count' for divide action"}
                else:
                    result = await call_rhino("/curve/divide", "POST", {"id": curve_id, "count": count})
            elif action == "extend":
                curve_id = arguments.get("id")
                end = arguments.get("end")
                length = arguments.get("length")
                if curve_id is None or end is None or length is None:
                    result = {"success": False, "data": "Missing required parameters 'id', 'end', and 'length' for extend action"}
                else:
                    # Convert end from integer (0/1) to string ("start"/"end") for C# handler
                    end_str = "start" if end == 0 else "end"
                    result = await call_rhino("/curve/extend", "POST", {"id": curve_id, "end": end_str, "length": length})
            elif action == "trim":
                curve_id = arguments.get("id")
                parameter = arguments.get("parameter")
                t0 = arguments.get("t0")
                t1 = arguments.get("t1")
                if parameter is not None and (t0 is None and t1 is None):
                    t0 = 0.0
                    t1 = parameter
                if not curve_id or t0 is None or t1 is None:
                    result = {"success": False, "data": "Missing required parameters for trim action (need 'id', 't0', and 't1')"}
                else:
                    payload = {"id": curve_id, "t0": t0, "t1": t1}
                    result = await call_rhino("/curve/trim", "POST", payload)
            elif action == "split":
                curve_id = arguments.get("id")
                parameter = arguments.get("parameter")
                if not curve_id or parameter is None:
                    result = {"success": False, "data": "Missing required parameters 'id' and 'parameter' for split action"}
                else:
                    result = await call_rhino("/curve/split", "POST", {"id": curve_id, "parameter": parameter})
            elif action == "rebuild":
                curve_id = arguments.get("id")
                if not curve_id:
                    result = {"success": False, "data": "Missing required parameter 'id' for rebuild action"}
                else:
                    payload = {"id": curve_id}
                    if "degree" in arguments:
                        payload["degree"] = arguments["degree"]
                    if "pointCount" in arguments:
                        payload["pointCount"] = arguments["pointCount"]
                    result = await call_rhino("/curve/rebuild", "POST", payload)
            elif action == "fillet":
                id1 = arguments.get("id1")
                id2 = arguments.get("id2")
                radius = arguments.get("radius")
                if not id1 or not id2 or radius is None:
                    result = {"success": False, "data": "Missing required parameters 'id1', 'id2', and 'radius' for fillet action"}
                else:
                    result = await call_rhino("/curve/fillet", "POST", {"id1": id1, "id2": id2, "radius": radius})
            else:
                result = {"success": False, "data": f"Invalid action '{action}'. Valid actions: join, explode, divide, extend, trim, split, rebuild, fillet"}

        case "rhino_material_ops":
            action = arguments.get("action")
            if action == "list":
                result = await call_rhino("/materials", "GET", {})
            elif action == "create":
                name = arguments.get("name")
                color = arguments.get("color")
                if not name or not color:
                    result = {"success": False, "data": "Missing required parameters 'name' and 'color' for create action"}
                else:
                    payload = {"name": name, "color": color}
                    # Optional parameters
                    if "shininess" in arguments:
                        payload["shininess"] = arguments["shininess"]
                    if "transparency" in arguments:
                        payload["transparency"] = arguments["transparency"]
                    if "reflectivity" in arguments:
                        payload["reflectivity"] = arguments["reflectivity"]
                    result = await call_rhino("/materials", "POST", payload)
            elif action == "delete":
                name = arguments.get("name")
                if not name:
                    result = {"success": False, "data": "Missing required parameter 'name' for delete action"}
                else:
                    result = await call_rhino("/materials", "DELETE", {"name": name})
            elif action == "assign":
                name = arguments.get("name")
                obj_id = arguments.get("id")
                obj_ids = arguments.get("ids")
                if not name or (not obj_id and not obj_ids):
                    result = {"success": False, "data": "Missing required parameters for assign action (need 'name' and either 'id' or 'ids')"}
                else:
                    payload = {"material": name}
                    if obj_id:
                        payload["id"] = obj_id
                    if obj_ids:
                        payload["ids"] = obj_ids
                    result = await call_rhino("/materials/assign", "POST", payload)
            else:
                result = {"success": False, "data": f"Invalid action '{action}'. Valid actions: list, create, delete, assign"}

        # ========================================
        # Phase A: Core Operations (14 handlers)
        # ========================================

        # Intersection operations
        case "rhino_intersect_curves":
            # Map curveId1/curveId2 to id1/id2
            args = dict(arguments)
            if "curveId1" in args:
                args["id1"] = args.pop("curveId1")
            if "curveId2" in args:
                args["id2"] = args.pop("curveId2")
            result = await call_rhino("/intersect/curves", "POST", args)

        case "rhino_intersect_breps":
            # Map brepId1/brepId2 to id1/id2
            args = dict(arguments)
            if "brepId1" in args:
                args["id1"] = args.pop("brepId1")
            if "brepId2" in args:
                args["id2"] = args.pop("brepId2")
            result = await call_rhino("/intersect/breps", "POST", args)

        case "rhino_intersect_plane":
            # Convert planeOrigin/planeNormal to nested plane object
            args = dict(arguments)
            if "planeOrigin" in args and "planeNormal" in args:
                args["plane"] = {
                    "origin": args.pop("planeOrigin"),
                    "normal": args.pop("planeNormal")
                }
            result = await call_rhino("/intersect/plane", "POST", args)

        # Project/Pull operations
        # Offset Brep
        # Split/Trim operations
        case "rhino_split_brep":
            # Convert planeOrigin/planeNormal to nested plane object
            args = dict(arguments)
            if "planeOrigin" in args and "planeNormal" in args:
                args["plane"] = {
                    "origin": args.pop("planeOrigin"),
                    "normal": args.pop("planeNormal")
                }
            result = await call_rhino("/split/brep", "POST", args)

        case "rhino_trim_brep":
            # Convert planeOrigin/planeNormal to nested plane object
            args = dict(arguments)
            if "planeOrigin" in args and "planeNormal" in args:
                args["plane"] = {
                    "origin": args.pop("planeOrigin"),
                    "normal": args.pop("planeNormal")
                }
            # Convert keepSide from string to int
            if "keepSide" in args:
                keep_side = args["keepSide"]
                if keep_side == "positive":
                    args["keepSide"] = 0
                elif keep_side == "negative":
                    args["keepSide"] = 1
            result = await call_rhino("/trim/brep", "POST", args)

        # SubD tools
        case "rhino_subd_to_brep":
            args = dict(arguments)
            if "id" in args and "subdId" not in args:
                args["subdId"] = args.pop("id")
            result = await call_rhino("/subd/to-brep", "POST", args)

        # Mesh tools - Creation
        # Mesh tools - Editing
        # Analysis tools - Curvature
        # Analysis tools - Point/Curve Evaluation
        # Analysis tools - Topology Queries
        # Knowledge Graph tools
        case "knowledge_query":
            intent = arguments.get("intent")
            tool = arguments.get("tool")
            depth = arguments.get("depth")  # None means default to "context"
            context_name = arguments.get("context_name")
            try:
                # Use tiered query system - Claude decides the depth
                knowledge_result = query_knowledge_tiered(
                    intent=intent,
                    tool=tool,
                    depth=depth,
                    context_name=context_name,
                )
                result = {"success": True, "data": knowledge_result}
            except Exception as e:
                result = {"success": False, "data": f"Knowledge query failed: {str(e)}"}

        case "knowledge_record":
            intent = arguments.get("intent")
            action = arguments.get("action")
            outcome = arguments.get("outcome")
            correction_of = arguments.get("correction_of")

            if not intent or not action or not outcome:
                result = {"success": False, "data": "Missing required parameters: intent, action, outcome"}
            else:
                try:
                    record_result = record_knowledge(
                        intent=intent,
                        action=action,
                        outcome=outcome,
                        correction_of=correction_of
                    )
                    result = {"success": True, "data": record_result}
                except Exception as e:
                    result = {"success": False, "data": f"Knowledge record failed: {str(e)}"}

        case "parse_command":
            command_string = arguments.get("command_string")
            mode_hint = arguments.get("mode")

            if not command_string:
                result = {"success": False, "data": "Missing required parameter: command_string"}
            else:
                try:
                    parsed = command_learner.knowledge_store.parse_command_string(
                        command_string=command_string,
                        mode=mode_hint
                    )
                    if parsed:
                        result = {"success": True, "data": parsed}
                    else:
                        result = {"success": False, "data": "Could not parse command string"}
                except Exception as e:
                    result = {"success": False, "data": f"Parse failed: {str(e)}"}

        # Command Learning tools
        case "rhino_command_learn":
            result = {
                "success": False,
                "data": (
                    "rhino_command_learn is deprecated and disabled. "
                    "Use typed Rook tools or a known-safe fully scripted rhino_command."
                ),
            }

        case "rhino_command_observations":
            command = arguments.get("command")
            try:
                if command:
                    # Get observations for specific command
                    observations = observation_store.get_by_command(command)
                    result = {
                        "success": True,
                        "data": {
                            "command": command,
                            "observation_count": len(observations),
                            "observations": [obs.to_dict() for obs in observations[-10:]]  # Last 10
                        }
                    }
                else:
                    # Get stats for all commands
                    stats = observation_store.get_stats()
                    result = {"success": True, "data": stats}
            except Exception as e:
                result = {"success": False, "data": f"Query failed: {str(e)}"}

        case "rhino_command_experiment":
            command_name = arguments.get("command")
            variations = arguments.get("variations", [])
            intent = arguments.get("intent")

            if not command_name or not variations:
                result = {"success": False, "data": "Missing required parameters: command, variations"}
            else:
                try:
                    rhino_url = get_rhino_host()
                    if rhino_url is None:
                        result = {"success": False, "data": "No Rhino instance discovered. Ensure Rhino is running with RookNative loaded."}
                    else:
                        async with native_client(timeout=TIMEOUT) as client:
                            observer = CommandObserver(
                                http_client=client,
                                base_url=rhino_url,
                                store=observation_store
                            )
                            observations = await observer.experiment_with_command(
                                command_name=command_name,
                                variations=variations,
                                intent=intent
                            )
                            # Summarize results
                            summaries = []
                            for obs in observations:
                                summaries.append({
                                    "syntax": obs.full_syntax,
                                    "success": obs.success,
                                    "objects_created": obs.result.objects_created,
                                    "dialogue_steps": len(obs.dialogue),
                                    "error": obs.result.error_message
                                })

                            successful = sum(1 for obs in observations if obs.success)
                            result = {
                                "success": True,
                                "data": {
                                    "command": command_name,
                                    "variations_tried": len(variations),
                                    "successful": successful,
                                    "failed": len(variations) - successful,
                                    "results": summaries
                                }
                            }
                except Exception as e:
                    result = {"success": False, "data": f"Experiment failed: {str(e)}"}

        case "rhino_command_queue":
            priority_filter = arguments.get("priority")
            try:
                queue = command_learner.get_learning_queue()
                if priority_filter:
                    queue = [q for q in queue if q["priority"] == priority_filter]
                result = {
                    "success": True,
                    "data": {
                        "total_commands": len(queue),
                        "queue": queue
                    }
                }
            except Exception as e:
                result = {"success": False, "data": f"Queue failed: {str(e)}"}

        case "rhino_command_consolidate":
            command = arguments.get("command")
            try:
                if command:
                    # Consolidate single command
                    pattern = command_learner.consolidate_command(command)
                    if pattern:
                        # Auto-regenerate tiered knowledge for just this command (fast)
                        tiering_result = _regenerate_tiered_knowledge(command=command)
                        result = {
                            "success": True,
                            "data": {
                                "command": command,
                                "pattern": pattern.to_dict(),
                                "tiering": tiering_result
                            }
                        }
                    else:
                        result = {"success": False, "data": f"No observations found for {command}"}
                else:
                    # Consolidate all commands with observations
                    all_commands = observation_store.get_all_commands()
                    consolidated = []
                    for cmd in all_commands:
                        pattern = command_learner.consolidate_command(cmd)
                        if pattern:
                            consolidated.append({
                                "command": cmd,
                                "modes": list(pattern.modes.keys()),
                                "observations": pattern.observations_count
                            })
                    # Auto-regenerate tiered knowledge to keep it in sync
                    tiering_result = _regenerate_tiered_knowledge()
                    result = {
                        "success": True,
                        "data": {
                            "consolidated_count": len(consolidated),
                            "commands": consolidated,
                            "tiering": tiering_result
                        }
                    }
            except Exception as e:
                result = {"success": False, "data": f"Consolidation failed: {str(e)}"}

        case "rhino_command_select":
            intent = arguments.get("intent")
            if not intent:
                result = {"success": False, "data": "Missing required parameter: intent"}
            else:
                try:
                    selection = command_learner.select_command(intent)
                    result = {"success": True, "data": selection}
                except Exception as e:
                    result = {"success": False, "data": f"Selection failed: {str(e)}"}

        case "rhino_command_knowledge" | "rhino_knowledge_query":
            command = arguments.get("command")
            try:
                if command:
                    pattern = command_learner.knowledge_store.get(command)
                    if pattern:
                        result = {"success": True, "data": pattern.to_dict()}
                    else:
                        result = {"success": False, "data": f"No knowledge found for {command}"}
                else:
                    all_patterns = command_learner.knowledge_store.get_all()
                    result = {
                        "success": True,
                        "data": {
                            "total_commands": len(all_patterns),
                            "commands": {
                                name: {
                                    "description": p.description,
                                    "modes": list(p.modes.keys()),
                                    "observations_count": p.observations_count
                                }
                                for name, p in all_patterns.items()
                            }
                        }
                    }
            except Exception as e:
                result = {"success": False, "data": f"Knowledge query failed: {str(e)}"}

        case "rhino_command_knowledge_reload":
            try:
                knowledge_count = command_learner.knowledge_store.reload()
                obs_count = command_learner.observation_store.reload()
                result = {
                    "success": True,
                    "data": {
                        "message": f"Reloaded {knowledge_count} command patterns and {obs_count} observations from disk",
                        "patterns_loaded": knowledge_count,
                        "observations_loaded": obs_count
                    }
                }
            except Exception as e:
                result = {"success": False, "data": f"Reload failed: {str(e)}"}

        # Hybrid Investigator handlers (learning and execution)
        case "rhino_learn_next":
            phase = arguments.get("phase")
            category = arguments.get("category")
            try:
                from .learning.hybrid_investigator import HybridInvestigator
                from .learning.graph import KnowledgeGraphV2

                # Create investigator WITH knowledge graph for meta-learning loop
                kg = KnowledgeGraphV2()
                investigator = HybridInvestigator(kg=kg)

                # Create dialogue executor using CommandObserver
                async def dialogue_executor(command: str, inputs: list[str]) -> dict:
                    """Execute command dialogue using CommandObserver."""
                    from .learning.command_observer import CommandObserver

                    async with native_client() as client:
                        observer = CommandObserver(client, store=observation_store)

                        # Execute using the observer which handles dialogue properly
                        observation = await observer.execute_interactive(
                            command=command,
                            inputs=inputs,
                        )

                        return {
                            "success": observation.success and observation.result.objects_created > 0,
                            "dialogue_steps": len(observation.dialogue),
                            "objects_created": observation.result.objects_created,
                            "error": observation.result.error_message,
                            "dialogue": [
                                {
                                    "prompt": step.prompt,
                                    "input": step.input_value,
                                    "options": step.options_available,
                                }
                                for step in observation.dialogue
                            ]
                        }

                # Learn next command
                learn_result = await investigator.learn_next_from_roadmap(
                    dialogue_executor=dialogue_executor,
                    phase=phase,
                    category=category
                )

                if learn_result is None:
                    result = {
                        "success": True,
                        "data": {
                            "message": "All commands in roadmap have been learned!",
                            "progress": investigator.get_learning_progress()
                        }
                    }
                else:
                    result = {
                        "success": learn_result.success,
                        "data": {
                            **learn_result.to_dict(),
                            "progress": investigator.get_learning_progress()
                        }
                    }
            except Exception as e:
                logger.error(f"rhino_learn_next failed: {e}", exc_info=True)
                result = {"success": False, "data": f"Learning failed: {str(e)}"}

        case "rhino_execute_intent":
            intent = arguments.get("intent")
            if not intent:
                result = {"success": False, "data": "Missing required parameter: intent"}
            else:
                try:
                    from .learning.intent_orchestrator import IntentOrchestrator
                    from .learning.graph import KnowledgeGraphV2
                    from .learning.command_knowledge_store import CommandKnowledgeStore
                    # record_knowledge is already imported at module level

                    # I3: Pass knowledge_store + KG so the slow path
                    # (command-string resolution for Loft/Sweep/etc.) works.
                    kg = KnowledgeGraphV2()
                    try:
                        ks = CommandKnowledgeStore()
                    except Exception:
                        ks = None  # Graceful degradation if store not available

                    # H1: Bind the user-selected port so all internal calls
                    # (direct API, /command, interactive) target the correct
                    # Rhino instance in multi-instance scenarios.
                    async def bound_caller(endpoint, method="GET", data=None):
                        return await call_rhino(endpoint, method, data, port=port)

                    # M1: Query current selection to build geometry context.
                    # Native /selection returns {count, objects: [{id, type, ...}]}.
                    # We extract IDs and types so the planner can inject them
                    # into operations like "move the selected objects".
                    geo_context = None
                    try:
                        sel_resp = await bound_caller("/selection", "GET", None)
                        if sel_resp.get("success"):
                            sel_data = sel_resp.get("data", {})
                            if isinstance(sel_data, dict):
                                objects = sel_data.get("objects", [])
                                if objects:
                                    sel_ids = [
                                        obj["id"] for obj in objects
                                        if isinstance(obj, dict) and "id" in obj
                                    ]
                                    geo_types = {
                                        obj["id"]: obj.get("type", "object")
                                        for obj in objects
                                        if isinstance(obj, dict) and "id" in obj
                                    }
                                    if sel_ids:
                                        geo_context = {
                                            "selected_ids": sel_ids,
                                            "geometry_types": geo_types,
                                        }
                    except Exception:
                        pass  # Selection query failed — proceed without context

                    orchestrator = IntentOrchestrator(
                        http_caller=bound_caller,
                        knowledge_store=ks,
                        knowledge_graph=kg,
                        recorder=record_knowledge,
                    )
                    exec_result = await orchestrator.run(intent, context=geo_context)

                    result = {
                        "success": exec_result["success"],
                        "data": exec_result,
                    }
                except Exception as e:
                    logger.error(f"rhino_execute_intent failed: {e}", exc_info=True)
                    result = {"success": False, "data": f"Execution failed: {str(e)}"}

        case "rhino_learning_progress":
            try:
                from .learning.hybrid_investigator import HybridInvestigator
                from .learning.graph import KnowledgeGraphV2

                # Create investigator with knowledge graph for consistent behavior
                kg = KnowledgeGraphV2()
                investigator = HybridInvestigator(kg=kg)
                progress = investigator.get_learning_progress()

                result = {
                    "success": True,
                    "data": progress
                }
            except Exception as e:
                result = {"success": False, "data": f"Progress query failed: {str(e)}"}

        # Session Recording handlers
        # AI Gumball handlers
        # Grasshopper handlers
        case "gh_status":
            result = await call_rhino("/gh/status", "GET", port=port)
            result = normalize_gh_status_result(result)

        case "gh_edit":
            if "epoch" not in arguments:
                result = {"success": False, "data": "Missing required parameter: epoch"}
            else:
                result = await call_rhino("/gh/edit", "POST", arguments, port=port)
                result = apply_gh_edit_contract(result, strict_partial_success=True)
                # Record to session history
                if result.get("success") or result.get("partial_success"):
                    try:
                        await _record_gh_to_session(
                            action="gh_edit",
                            params=arguments,
                            result=result,
                            port=port,
                        )
                    except Exception:
                        pass  # Don't fail the edit if session recording fails

        case "gh_connect":
            result = await _execute_gh_connect_with_knowledge(arguments, port)

        case "gh_undo":
            result = await call_rhino("/gh/undo", "POST", port=port)
            if result.get("success"):
                try:
                    await _record_gh_to_session(
                        action="gh_undo",
                        params={},
                        result=result,
                        port=port,
                    )
                except Exception:
                    pass

        case "gh_library":
            # Build query string for GET request
            params = {}
            if "search" in arguments and arguments["search"] != "":
                params["search"] = arguments["search"]
            if "category" in arguments and arguments["category"] != "":
                params["category"] = arguments["category"]
            if arguments.get("limit"):
                params["limit"] = arguments["limit"]
            if "exact" in arguments:
                params["exact"] = arguments["exact"]
            result = _project_gh_library_result(
                arguments,
                await call_rhino("/gh/library", "GET", params, port=port),
            )

        case "gh_create_component":
            result = await call_rhino("/gh/create-component", "POST", arguments, port=port)
            created_guid = _extract_gh_result_guid(result)
            await _record_gh_to_session(
                action="gh_create_component",
                params=arguments,
                result=result,
                port=port,
                components_created=[created_guid] if created_guid else [],
            )

        case "gh_create_slider":
            result = await call_rhino("/gh/create-slider", "POST", arguments, port=port)
            created_guid = _extract_gh_result_guid(result)
            await _record_gh_to_session(
                action="gh_create_slider",
                params=arguments,
                result=result,
                port=port,
                components_created=[created_guid] if created_guid else [],
            )

        case "gh_create_panel":
            result = await call_rhino("/gh/create-panel", "POST", arguments, port=port)
            created_guid = _extract_gh_result_guid(result)
            await _record_gh_to_session(
                action="gh_create_panel",
                params=arguments,
                result=result,
                port=port,
                components_created=[created_guid] if created_guid else [],
            )

        case "gh_get_value":
            guid = arguments.get("guid")
            if not guid:
                result = {"success": False, "data": "Missing required parameter: guid"}
            else:
                result = await call_rhino("/gh/value", "GET", {"guid": guid}, port=port)

        case "gh_set_value":
            result = await _execute_gh_set_value_with_knowledge(arguments, port)

        case "gh_set_script":
            guid = arguments.get("guid")
            if not guid:
                result = {"success": False, "data": "Missing required parameter: guid"}
            else:
                payload = {"guid": guid}
                if "script" in arguments:
                    payload["script"] = arguments["script"]
                result = await call_rhino("/gh/script", "POST", payload, port=port)
            await _record_gh_to_session(
                action="gh_set_script",
                params=arguments,
                result=result,
                port=port,
                components_affected=[guid] if guid else [],
            )

        case "gh_update_script":
            guid = arguments.get("guid")
            result = await _execute_gh_update_script(arguments, port)
            await _record_gh_to_session(
                action="gh_update_script",
                params={k: v for k, v in arguments.items() if k != "code"},
                result=result,
                port=port,
                components_affected=[guid] if guid else [],
            )

        case "gh_set_script_pins":
            guid = arguments.get("guid")
            result = await _execute_gh_set_script_pins(arguments, port)
            await _record_gh_to_session(
                action="gh_set_script_pins",
                params=arguments,
                result=result,
                port=port,
                components_affected=[guid] if guid else [],
            )

        case "gh_create_python_script":
            # Alias for gh_create_script(language="python"). Delegates to the
            # shared helper for single-source implementation; session history
            # preserves the alias action name for audit continuity, and
            # tool_name is threaded so unexpected-exception wrappers keep the
            # historical alias-specific prefix.
            result = await _execute_gh_create_script(
                "python", arguments, port,
                tool_name="gh_create_python_script",
            )
            component_guid = None
            if result.get("success") and isinstance(result.get("data"), dict):
                component_guid = result["data"].get("component_guid")
            await _record_gh_to_session(
                action="gh_create_python_script",
                params={k: v for k, v in arguments.items() if k != "code"},  # Don't log full code
                result=result,
                port=port,
                components_created=[component_guid] if component_guid else [],
            )

        case "gh_create_csharp_script":
            # Alias for gh_create_script(language="csharp"). Delegates to the
            # shared helper; action name preserved for audit continuity and
            # tool_name threaded so unexpected-exception wrappers keep the
            # historical alias-specific prefix.
            result = await _execute_gh_create_script(
                "csharp", arguments, port,
                tool_name="gh_create_csharp_script",
            )
            component_guid = None
            if result.get("success") and isinstance(result.get("data"), dict):
                component_guid = result["data"].get("component_guid")
            await _record_gh_to_session(
                action="gh_create_csharp_script",
                params={k: v for k, v in arguments.items() if k != "code"},
                result=result,
                port=port,
                components_created=[component_guid] if component_guid else [],
            )

        case "gh_create_script":
            # Unified entry point: language discriminator required. Ambiguity is
            # resolved at the API boundary (schema enum + helper redundant check)
            # — see 2026-04-21 gh-script-component-routing design-pass memo §PR-2.
            language = arguments.get("language")
            result = await _execute_gh_create_script(language, arguments, port)
            component_guid = None
            if result.get("success") and isinstance(result.get("data"), dict):
                component_guid = result["data"].get("component_guid")
            await _record_gh_to_session(
                action="gh_create_script",
                params={k: v for k, v in arguments.items() if k != "code"},
                result=result,
                port=port,
                components_created=[component_guid] if component_guid else [],
            )

        case "chirp_create":
            result, terminal_chirp_failure, deterministic_only = await _execute_chirp_create(
                arguments,
                port,
            )
            result_data = result.get("data") if isinstance(result, dict) else None
            deferred_inference_creation = (
                not deterministic_only
                and isinstance(result_data, dict)
                and result_data.get("verification_deferred") is True
            )
            if not terminal_chirp_failure and not deferred_inference_creation:
                await _record_gh_to_session(
                    action="chirp_create",
                    params=arguments,
                    result=result,
                    port=port,
                    components_created=[result.get("data", {}).get("component_guid", "")] if isinstance(result.get("data"), dict) and result.get("success") else [],
                )

        case "gh_set_reference":
            param_guid = arguments.get("paramGuid")
            rhino_obj_id = arguments.get("rhinoObjectId")
            if not param_guid or not rhino_obj_id:
                result = {"success": False, "data": "Missing required parameters: paramGuid and rhinoObjectId"}
            else:
                # Map to C# parameter names: guid and rhinoId
                result = await call_rhino("/gh/set-reference", "POST", {"guid": param_guid, "rhinoId": rhino_obj_id}, port=port)
            await _record_gh_to_session(
                action="gh_set_reference",
                params=arguments,
                result=result,
                port=port,
                components_affected=[param_guid] if param_guid else [],
            )

        case "gh_get_reference":
            guid = arguments.get("guid")
            if not guid:
                result = {"success": False, "data": "Missing required parameter: guid"}
            else:
                result = await call_rhino("/gh/get-reference", "GET", {"guid": guid}, port=port)

        case "gh_clear_reference":
            guid = arguments.get("guid")
            if not guid:
                result = {"success": False, "data": "Missing required parameter: guid"}
            else:
                result = await call_rhino("/gh/clear-reference", "POST", {"guid": guid}, port=port)
            await _record_gh_to_session(
                action="gh_clear_reference",
                params=arguments,
                result=result,
                port=port,
                components_affected=[guid] if guid else [],
            )

        case "gh_bake_output":
            result = await call_rhino("/gh/bake", "POST", arguments, port=port)
            # Derive affected components from result (covers bakeAll) or fall back to request targets
            affected = []
            result_data = result.get("data") if isinstance(result, dict) else None
            if isinstance(result_data, dict):
                per_target = result_data.get("perTarget", [])
                if isinstance(per_target, list) and per_target:
                    affected = [t.get("instanceGuid", "") for t in per_target if isinstance(t, dict) and t.get("instanceGuid")]
            if not affected and isinstance(arguments.get("targets"), list):
                affected = [t.get("instanceGuid", "") for t in arguments["targets"] if isinstance(t, dict) and t.get("instanceGuid")]
            await _record_gh_to_session(
                action="gh_bake_output",
                params=arguments,
                result=result,
                port=port,
                components_affected=affected,
            )

        case "gh_solve":
            result = await call_rhino("/gh/solve", "POST", arguments, port=port)
            await _record_gh_to_session(
                action="gh_solve",
                params=arguments,
                result=result,
                port=port,
            )

        case "gh_wait_for_solve_readiness":
            timeout_ms = arguments.get("timeout_ms", 10_000)
            result = await _wait_for_gh_solve_readiness(
                arguments.get("readiness_receipt_id"),
                port,
                timeout_ms=timeout_ms,
            )

        case "gh_delete":
            result = await _execute_gh_delete_with_knowledge(arguments, port)

        case "gh_preview":
            result = await call_rhino("/gh/preview", "POST", arguments, port=port)
            await _record_gh_to_session(
                action="gh_preview",
                params=arguments,
                result=result,
                port=port,
                components_affected=_normalize_gh_guid_list(arguments.get("guids")),
            )

        case "gh_clear":
            result = await call_rhino("/gh/clear", "POST", port=port)
            await _record_gh_to_session(
                action="gh_clear",
                params=arguments,
                result=result,
                port=port,
            )

        case "gh_document_open":
            path = arguments.get("path")
            if not path:
                result = {"success": False, "data": "Missing required parameter: path"}
            else:
                result = await call_rhino("/gh/document/open", "POST", {"path": path}, port=port)
            await _record_gh_to_session(
                action="gh_document_open",
                params=arguments,
                result=result,
                port=port,
            )

        case "gh_document_new":
            result = await call_rhino("/gh/document/new", "POST", port=port)
            await _record_gh_to_session(
                action="gh_document_new",
                params=arguments,
                result=result,
                port=port,
            )

        case "gh_learn_directory":
            # Batch learning from directory of GH/GHX files
            directory = arguments.get("directory")
            if not directory:
                result = {"success": False, "data": "Missing required parameter: directory"}
            else:
                import os
                from pathlib import Path

                dir_path = Path(directory)
                if not dir_path.exists():
                    result = {"success": False, "data": f"Directory not found: {directory}"}
                else:
                    recursive = arguments.get("recursive", True)
                    limit = arguments.get("limit")

                    # Find all GH/GHX files
                    if recursive:
                        gh_files = list(dir_path.rglob("*.gh")) + list(dir_path.rglob("*.ghx"))
                    else:
                        gh_files = list(dir_path.glob("*.gh")) + list(dir_path.glob("*.ghx"))

                    if limit:
                        gh_files = gh_files[:limit]

                    processed = 0
                    succeeded = 0
                    failed = 0
                    recipes_created = []
                    errors = []

                    for gh_file in gh_files:
                        processed += 1
                        file_path = str(gh_file)

                        try:
                            # 1. Open the file
                            open_result = await call_rhino("/gh/document/open", "POST", {"path": file_path}, port=port)
                            if not open_result.get("success"):
                                failed += 1
                                errors.append({"file": gh_file.name, "error": f"Failed to open: {open_result.get('data')}"})
                                continue

                            # Small delay to let GH settle
                            await asyncio.sleep(0.3)

                            # 2. Extract recipe using existing tool logic
                            try:
                                from .learning.recipe_extraction import extract_recipe
                                from .learning.recipe_classification import classify_recipe

                                # Get canvas state
                                query_result = await call_rhino("/gh/query", "GET", port=port)
                                if not query_result.get("success"):
                                    failed += 1
                                    errors.append({"file": gh_file.name, "error": "Failed to query canvas"})
                                    continue

                                canvas_state = query_result.get("data", {})
                                objects = canvas_objects_from_payload(canvas_state)
                                if not isinstance(canvas_state, dict):
                                    canvas_state = {"objects": objects}
                                if not objects:
                                    failed += 1
                                    errors.append({"file": gh_file.name, "error": "No objects on canvas"})
                                    continue

                                # Get connection data for each component (same as gh_extract_recipe)
                                connections_data = {}
                                for obj in objects:
                                    guid = canvas_component_guid(obj)
                                    if guid:
                                        conn_result = await call_rhino("/gh/connections", "GET", {"guid": guid}, port=port)
                                        if conn_result.get("success"):
                                            comp_data = conn_result.get("data", {})
                                            transformed_inputs = []
                                            for inp in connection_inputs_from_payload(comp_data):
                                                transformed_sources = []
                                                for src in connection_sources_from_input(inp):
                                                    transformed_sources.append({
                                                        "guid": connection_source_guid(src),
                                                        "param": connection_param_name(src, "output"),
                                                    })
                                                transformed_inputs.append({
                                                    "name": connection_param_name(inp),
                                                    "sources": transformed_sources,
                                                })
                                            if transformed_inputs:
                                                connections_data[guid] = {"inputs": transformed_inputs}

                                # Extract recipe data
                                draft = extract_recipe(
                                    canvas_state=canvas_state,
                                    connections_data=connections_data,
                                    source_definition=gh_file.name,
                                    use_dspy=True,
                                )
                                if draft:
                                    # Classify the recipe using component names
                                    component_names = [c.get("name", "") for c in draft.components]
                                    classification = classify_recipe(component_names, use_dspy=True)

                                    # Apply classification to draft
                                    if classification.get("suggested_name"):
                                        draft.suggested_name = classification["suggested_name"]
                                    if classification.get("tags"):
                                        draft.detected_tags = classification["tags"]
                                    if classification.get("intents"):
                                        draft.suggested_intents = classification["intents"]

                                    # Save to pattern store using PatternNote
                                    from .learning.pattern_store import get_pattern_store
                                    from .learning.pattern_memory import PatternNote
                                    store = get_pattern_store()

                                    recipe_name = draft.suggested_name or gh_file.stem
                                    pattern = PatternNote(
                                        name=recipe_name,
                                        pattern_type="recipe",
                                        solution_brief=draft.description or f"Recipe from {gh_file.name}",
                                        components_needed=component_names,
                                        trigger_intents=draft.suggested_intents or [],
                                        tags=draft.detected_tags or [],
                                        wiring=draft.wiring,
                                        input_structure=draft.input_structure,
                                        output_type=draft.output_type,
                                        source_definition=gh_file.name,
                                        created_from="batch_extraction",
                                    )
                                    store.add(pattern)

                                    succeeded += 1
                                    recipes_created.append({
                                        "file": gh_file.name,
                                        "pattern_id": pattern.pattern_id,
                                        "name": recipe_name,
                                        "components": len(draft.components),
                                        "connections": len(draft.wiring),
                                    })
                                else:
                                    failed += 1
                                    errors.append({"file": gh_file.name, "error": "Failed to extract recipe"})
                            except Exception as extract_err:
                                failed += 1
                                errors.append({"file": gh_file.name, "error": f"Extract error: {str(extract_err)}"})

                            # 3. Clear canvas for next file
                            await call_rhino("/gh/clear", "POST", port=port)

                        except Exception as e:
                            failed += 1
                            errors.append({"file": gh_file.name, "error": str(e)})

                    result = {
                        "success": True,
                        "data": {
                            "processed": processed,
                            "succeeded": succeeded,
                            "failed": failed,
                            "recipes": recipes_created,
                            "errors": errors[:10] if len(errors) > 10 else errors,  # Limit error output
                            "total_files_found": len(gh_files),
                        }
                    }
                    if current_gh_dispatch_context() is not None:
                        clear_observed_gh_document_id()
                        final_status = await call_rhino(
                            "/gh/status", "GET", port=port
                        )
                        if not final_status.get("success"):
                            result = final_status

        case "gh_move":
            result = await call_rhino("/gh/move", "POST", arguments, port=port)
            # Record to session - track affected components
            moved_guids = arguments.get("guids", [])
            if isinstance(moved_guids, str):
                moved_guids = [moved_guids]
            await _record_gh_to_session(
                action="gh_move",
                params=arguments,
                result=result,
                port=port,
                components_affected=moved_guids,
            )

        case "gh_canvas_cleanup":
            # Get parameters with defaults
            start_x = arguments.get("start_x", 50)
            start_y = arguments.get("start_y", 50)
            horizontal_gap = arguments.get("horizontal_gap", 30)
            vertical_gap = arguments.get("vertical_gap", 20)
            max_layer_width = arguments.get("max_layer_width", 4)
            dry_run = arguments.get("dry_run", False)

            # Step 1: Query all canvas objects
            query_result = await call_rhino("/gh/query", "GET", {}, port)
            if not query_result.get("success"):
                return {
                    "success": False,
                    "data": {"error": "Failed to query canvas", "details": query_result},
                }

            query_data = query_result.get("data", {})
            if isinstance(query_data, dict):
                all_objects = query_data.get("objects", [])
            elif isinstance(query_data, list):
                all_objects = query_data
            else:
                all_objects = []
            # Filter out GH_Group objects — they have huge bounding boxes and no
            # wire connections, which poisons the layout graph (causes stretching).
            # Groups are handled separately via /gh/groups + /gh/group-resize.
            GROUP_TYPE_NAMES = {"GH_Group", "Group"}
            components = [
                obj for obj in all_objects
                if isinstance(obj, dict) and obj.get("type") not in GROUP_TYPE_NAMES
            ]
            if not components:
                return {
                    "success": True,
                    "data": {"success": True, "message": "Canvas is empty, nothing to organize"},
                }

            # Step 2: Get connections for each component
            connections: dict[str, dict] = {}
            for comp in components:
                guid = canvas_component_guid(comp)
                if not guid:
                    continue
                conn_result = await call_rhino(f"/gh/connections?guid={guid}", "GET", {}, port)
                if conn_result.get("success"):
                    connections[guid] = conn_result.get("data", {})
                else:
                    connections[guid] = {"inputs": [], "outputs": []}

            # Step 2b: Query groups (for group-aware layout)
            groups_data = []
            try:
                groups_result = await call_rhino("/gh/groups", "GET", {}, port)
                if groups_result.get("success"):
                    group_payload = groups_result.get("data", {})
                    if isinstance(group_payload, dict):
                        groups_data = group_payload.get("groups", [])
                    elif isinstance(group_payload, list):
                        groups_data = group_payload
            except Exception:
                pass  # Groups endpoint may not exist on older plugin versions

            # Step 3: Build LayoutSettings from arguments
            settings = LayoutSettings(
                horizontal_gap=horizontal_gap,
                vertical_gap=vertical_gap,
                style=arguments.get("style", "expanded"),
                collision_detection=arguments.get("collision_detection", True),
                expand_by_height=arguments.get("expand_by_height", True),
                center_branches=arguments.get("center_branches", True),
                snap_to_grid=arguments.get("snap_to_grid", False),
                grid_size=arguments.get("grid_size", 8.0),
                anchor_guid=arguments.get("anchor_guid"),
            )

            # Step 4: Run CanvasLayout pipeline
            canvas_layout = CanvasLayout(settings)
            positions = canvas_layout.run(
                components=components,
                connections=connections,
                groups=groups_data,
                start_x=start_x,
                start_y=start_y,
                max_layer_width=max_layer_width,
            )

            result_data = {
                "success": True,
                "components_analyzed": len(components),
                "groups_excluded": len(all_objects) - len(components),
                "layers": canvas_layout.num_layers,
                "positions": positions,
                "settings": {
                    "style": settings.style,
                    "collision_detection": settings.collision_detection,
                    "expand_by_height": settings.expand_by_height,
                    "center_branches": settings.center_branches,
                },
            }

            # Step 5: Move components (unless dry run)
            if not dry_run and positions:
                move_positions = [
                    {"guid": guid, "x": pos["x"], "y": pos["y"]}
                    for guid, pos in positions.items()
                ]
                move_result = await call_rhino("/gh/move", "POST", {"positions": move_positions}, port)
                result_data["move_result"] = move_result
                result_data["dry_run"] = False

                # Step 6: Resize groups to fit members
                if groups_data:
                    for group in groups_data:
                        if not isinstance(group, dict):
                            continue
                        group_guid = group.get("guid") or group.get("Guid")
                        if group_guid:
                            try:
                                await call_rhino("/gh/group-resize", "POST", {
                                    "guid": group_guid,
                                    "padding": settings.group_padding,
                                }, port)
                            except Exception:
                                pass

                # Record to session
                await _record_gh_to_session(
                    action="gh_canvas_cleanup",
                    params=arguments,
                    result=result_data,
                    port=port,
                    components_affected=[p["guid"] for p in move_positions],
                )
            else:
                result_data["dry_run"] = True
                result_data["message"] = "Dry run - positions calculated but components not moved"

            return {"success": True, "data": result_data}

        case "gh_cluster":
            result = await call_rhino("/gh/cluster", "POST", arguments, port=port)
            # Record to session - track created cluster and removed components
            cluster_guid = None
            clustered_guids = arguments.get("guids", [])
            if isinstance(clustered_guids, str):
                clustered_guids = [clustered_guids]
            if result.get("success") and isinstance(result.get("data"), dict):
                cluster_guid = result["data"].get("Guid") or result["data"].get("guid")
            await _record_gh_to_session(
                action="gh_cluster",
                params=arguments,
                result=result,
                port=port,
                components_created=[cluster_guid] if cluster_guid else [],
                components_deleted=clustered_guids,  # Original components get absorbed into cluster
            )

        # GH Canvas Alignment handlers
        case "gh_align":
            guids = arguments.get("guids", [])
            direction = arguments.get("direction", "left")
            anchor = arguments.get("anchor", "first")

            if not guids or len(guids) < 2:
                result = {"success": False, "data": "Need at least 2 GUIDs to align"}
            else:
                # Query component positions
                query_result = await call_rhino("/gh/query", "GET", {}, port)
                if not query_result.get("success"):
                    result = {"success": False, "data": "Failed to query canvas"}
                else:
                    all_comps = canvas_objects_from_payload(query_result.get("data", {}))
                    guid_set = set(guids)
                    comps = [c for c in all_comps if canvas_component_guid(c) in guid_set]
                    if len(comps) < 2:
                        result = {"success": False, "data": f"Found {len(comps)} of {len(guids)} components"}
                    else:
                        move_positions = align_positions(comps, direction, anchor)
                        move_result = await call_rhino("/gh/move", "POST", {"positions": move_positions}, port)
                        result = {"success": True, "data": {"aligned": len(move_positions), "direction": direction, "move_result": move_result}}

        case "gh_distribute":
            guids = arguments.get("guids", [])
            axis = arguments.get("axis", "horizontal")
            spacing = arguments.get("spacing")

            if not guids or len(guids) < 2:
                result = {"success": False, "data": "Need at least 2 GUIDs to distribute"}
            else:
                query_result = await call_rhino("/gh/query", "GET", {}, port)
                if not query_result.get("success"):
                    result = {"success": False, "data": "Failed to query canvas"}
                else:
                    all_comps = canvas_objects_from_payload(query_result.get("data", {}))
                    guid_set = set(guids)
                    comps = [c for c in all_comps if canvas_component_guid(c) in guid_set]
                    if len(comps) < 2:
                        result = {"success": False, "data": f"Found {len(comps)} of {len(guids)} components"}
                    else:
                        move_positions = distribute_positions(comps, axis, spacing)
                        move_result = await call_rhino("/gh/move", "POST", {"positions": move_positions}, port)
                        result = {"success": True, "data": {"distributed": len(move_positions), "axis": axis, "move_result": move_result}}

        case "gh_straighten_wires":
            target_guids = arguments.get("guids")

            # Query canvas + connections
            query_result = await call_rhino("/gh/query", "GET", {}, port)
            if not query_result.get("success"):
                result = {"success": False, "data": "Failed to query canvas"}
            else:
                components = canvas_objects_from_payload(query_result.get("data", {}))
                if not components:
                    result = {"success": True, "data": {"straightened": 0, "message": "Canvas is empty"}}
                else:
                    connections: dict[str, dict] = {}
                    for comp in components:
                        guid = canvas_component_guid(comp)
                        if not guid:
                            continue
                        conn_result = await call_rhino(f"/gh/connections?guid={guid}", "GET", {}, port)
                        if conn_result.get("success"):
                            connections[guid] = conn_result.get("data", {})
                        else:
                            connections[guid] = {"inputs": [], "outputs": []}

                    move_positions = straighten_wire_positions(components, connections, target_guids)
                    if move_positions:
                        move_result = await call_rhino("/gh/move", "POST", {"positions": move_positions}, port)
                        result = {"success": True, "data": {"straightened": len(move_positions), "move_result": move_result}}
                    else:
                        result = {"success": True, "data": {"straightened": 0, "message": "No wires to straighten"}}

        # GH Knowledge System handlers
        case "gh_knowledge_query":
            from rook.learning.gh_knowledge import gh_query_knowledge
            intent = arguments.get("intent", "")
            depth = arguments.get("depth", "context")
            try:
                knowledge_result = gh_query_knowledge(intent, depth)
                result = {"success": True, "data": knowledge_result}
            except Exception as e:
                result = {"success": False, "data": f"Knowledge query failed: {str(e)}"}

        case "gh_knowledge_reload":
            from rook.learning.gh_knowledge import gh_reload_knowledge
            try:
                reload_result = gh_reload_knowledge()
                result = {
                    "success": True,
                    "data": {
                        "message": f"Reloaded: {reload_result.get('intents_loaded', 0)} component notes (UnifiedStore), {reload_result.get('components_loaded', 0)} gotcha entries (tiered)",
                        **reload_result
                    }
                }
            except Exception as e:
                result = {"success": False, "data": f"Knowledge reload failed: {str(e)}"}

        case "gh2_status":
            result = await _dispatch_gh2_live("/gh2/status", "POST", arguments, port=port)

        case "gh2_document":
            result = await _dispatch_gh2_live("/gh2/document", "POST", arguments, port=port)

        case "gh2_library":
            result = await _dispatch_gh2_live("/gh2/library", "POST", arguments, port=port)

        case "gh2_snapshot":
            result = await _dispatch_gh2_live("/gh2/snapshot", "POST", arguments, port=port)

        case "gh2_inspect_output":
            result = await _dispatch_gh2_live("/gh2/inspect-output", "POST", arguments, port=port)

        case "gh2_errors":
            result = await _dispatch_gh2_live("/gh2/errors", "POST", arguments, port=port)

        case "gh2_edit":
            result = await _dispatch_gh2_live("/gh2/edit", "POST", arguments, port=port)

        case "gh2_undo":
            result = await _dispatch_gh2_live("/gh2/undo", "POST", arguments, port=port)

        case "gh2_create_script":
            result = await _dispatch_gh2_live("/gh2/create-script", "POST", arguments, port=port)

        case "gh2_update_script":
            result = await _dispatch_gh2_live("/gh2/update-script", "POST", arguments, port=port)

        case "gh2_bake":
            from rook.gh2_graphroots.service import dispatch_gh2_bake
            result = await dispatch_gh2_bake(
                arguments,
                port=port,
                verified_instance=verified_instance,
                discovered_instances=discovered_instances,
                call_rhino_fn=call_rhino,
            )

        case "gh2_reference":
            result = await _dispatch_gh2_live("/gh2/reference", "POST", arguments, port=port)

        case "gh2_cluster":
            result = await _dispatch_gh2_live("/gh2/cluster", "POST", arguments, port=port)

        case "gh2_project_scan":
            from rook.gh2_index import scan_project
            allowed_keys = {"project_root", "project_id", "force_reindex", "max_files", "storage_root"}
            unknown_keys = sorted(set(arguments) - allowed_keys)
            if unknown_keys:
                result = {
                    "success": False,
                    "data": {
                        "error": "unknown_arguments",
                        "message": f"Unsupported argument(s): {', '.join(unknown_keys)}.",
                        "accepted_arguments": sorted(allowed_keys),
                    },
                }
            else:
                try:
                    scan_res = await asyncio.to_thread(
                        scan_project,
                        project_root=arguments.get("project_root", ""),
                        project_id=arguments.get("project_id"),
                        storage_root=arguments.get("storage_root"),
                        force_reindex=bool(arguments.get("force_reindex", False)),
                        max_files=arguments.get("max_files", 5000),
                    )
                    result = {"success": True, "data": scan_res}
                except Exception as exc:
                    result = {
                        "success": False,
                        "data": {"error": type(exc).__name__, "message": str(exc)},
                    }

        case "gh2_project_query":
            from rook.gh2_index import query_project
            allowed_keys = {
                "query", "project_root", "project_id", "storage_root",
                "file", "name", "new_path", "status", "limit", "offset",
            }
            unknown_keys = sorted(set(arguments) - allowed_keys)
            if unknown_keys:
                result = {
                    "success": False,
                    "data": {
                        "error": "unknown_arguments",
                        "message": f"Unsupported argument(s): {', '.join(unknown_keys)}.",
                        "accepted_arguments": sorted(allowed_keys),
                    },
                }
            else:
                try:
                    q_res = await asyncio.to_thread(
                        query_project,
                        query=arguments.get("query", ""),
                        project_root=arguments.get("project_root"),
                        project_id=arguments.get("project_id"),
                        storage_root=arguments.get("storage_root"),
                        file=arguments.get("file"),
                        name=arguments.get("name"),
                        new_path=arguments.get("new_path"),
                        status=arguments.get("status"),
                        limit=arguments.get("limit", 100),
                        offset=arguments.get("offset", 0),
                    )
                    result = {"success": bool(q_res.get("success")), "data": q_res}
                except Exception as exc:
                    result = {
                        "success": False,
                        "data": {"error": type(exc).__name__, "message": str(exc)},
                    }

        case "gh_query_observations":
            from rook.learning.gh_knowledge import gh_query_observations
            try:
                query_result = gh_query_observations(
                    operation=arguments.get("operation"),
                    component=arguments.get("component"),
                    outcome=arguments.get("outcome"),
                    search=arguments.get("search"),
                    limit=arguments.get("limit", 20)
                )
                result = {"success": True, "data": query_result}
            except Exception as e:
                result = {"success": False, "data": f"Observation query failed: {str(e)}"}

        case "gh_record_learning":
            from rook.learning.gh_knowledge import get_gh_knowledge_store
            try:
                operation = arguments.get("operation", "")
                pattern = arguments.get("pattern", "")
                correction = arguments.get("correction", "")

                if not all([operation, pattern, correction]):
                    result = {"success": False, "data": "Missing required fields: operation, pattern, correction"}
                else:
                    store = get_gh_knowledge_store()
                    recorded = store.record_operation_mistake(operation, pattern, correction)
                    if recorded:
                        result = {
                            "success": True,
                            "data": {
                                "message": f"Recorded learning for {operation}: {pattern}",
                                "operation": operation,
                                "pattern": pattern,
                                "correction": correction
                            }
                        }
                    else:
                        result = {"success": False, "data": f"Failed to record - unknown operation: {operation}"}
            except Exception as e:
                result = {"success": False, "data": f"Recording failed: {str(e)}"}

        # Session History Tools (Path 2 meta-learning)
        case "gh_session_current":
            from rook.learning.gh_session_history import get_session_recorder
            try:
                recorder = get_session_recorder()
                session_info = await recorder.get_current()
                if session_info:
                    result = {"success": True, "data": session_info}
                else:
                    result = {"success": True, "data": {"message": "No active session. Sessions start automatically when GH tools are used."}}
            except Exception as e:
                result = {"success": False, "data": f"Failed to get session: {str(e)}"}

        case "gh_session_history":
            from rook.learning.gh_session_history import get_session_recorder
            try:
                recorder = get_session_recorder()
                offset = arguments.get("offset", 0)
                limit = arguments.get("limit", 50)
                outcome = arguments.get("outcome")
                history = await recorder.get_history(offset=offset, limit=limit, outcome=outcome)
                result = {"success": True, "data": history}
            except Exception as e:
                result = {"success": False, "data": f"Failed to get history: {str(e)}"}

        case "gh_session_note":
            from rook.learning.gh_session_history import get_session_recorder
            try:
                note = arguments.get("note", "")
                entry_id = arguments.get("entry_id")
                if not note:
                    result = {"success": False, "data": "Note text is required"}
                else:
                    recorder = get_session_recorder()
                    note_result = await recorder.add_note(note, entry_id)
                    result = {"success": note_result.get("success", False), "data": note_result}
            except Exception as e:
                result = {"success": False, "data": f"Failed to add note: {str(e)}"}

        case "gh_session_end":
            from rook.learning.gh_session_history import get_session_recorder
            try:
                recorder = get_session_recorder()
                document = arguments.get("document")
                end_result = await recorder.end_session(document=document)
                if "error" in end_result:
                    result = {"success": False, "data": end_result}
                else:
                    result = {"success": True, "data": end_result}
            except Exception as e:
                result = {"success": False, "data": f"Failed to end session: {str(e)}"}

        case "gh_constraints":
            from rook.learning.constraints import get_constraint_checker
            try:
                checker = get_constraint_checker()
                component = arguments.get("component")
                components = arguments.get("components", [])
                category = arguments.get("category")

                if component:
                    # Single component query
                    constraints = checker.get_constraints(component)
                    if constraints:
                        result = {
                            "success": True,
                            "data": {
                                "component": constraints.component_name,
                                "category": constraints.category,
                                "constraints": constraints.to_dict(),
                                "summary": checker.get_constraint_summary(component),
                            }
                        }
                    else:
                        result = {
                            "success": True,
                            "data": {
                                "component": component,
                                "message": f"No constraints defined for '{component}'",
                                "available_components": checker.get_all_constrained_components(),
                            }
                        }
                elif components:
                    # Multiple components query
                    warnings = checker.get_warnings_for_components(components)
                    result = {
                        "success": True,
                        "data": {
                            "components_queried": components,
                            "warnings": [w.to_dict() for w in warnings],
                            "error_count": sum(1 for w in warnings if w.severity == "error"),
                            "warning_count": sum(1 for w in warnings if w.severity == "warning"),
                        }
                    }
                elif category:
                    # Category query
                    warnings = checker.get_warnings_by_category(category)
                    result = {
                        "success": True,
                        "data": {
                            "category": category,
                            "warnings": [w.to_dict() for w in warnings],
                            "component_count": len(set(w.component for w in warnings)),
                        }
                    }
                else:
                    # No filter - return summary
                    result = {
                        "success": True,
                        "data": {
                            "total_components": len(checker),
                            "available_components": checker.get_all_constrained_components(),
                            "hint": "Use 'component', 'components', or 'category' parameter to query specific constraints"
                        }
                    }
            except Exception as e:
                import traceback
                result = {"success": False, "data": f"Constraint query failed: {str(e)}", "traceback": traceback.format_exc()}

        case "gh_validate_scenarios":
            from rook.validation import generate_test_scenarios, get_category_coverage
            from rook.learning.pattern_store import get_pattern_store
            try:
                n_scenarios = arguments.get("n_scenarios", 50)
                categories = arguments.get("categories")
                seed = arguments.get("seed", 42)

                # Generate scenarios
                scenarios = generate_test_scenarios(
                    n_scenarios=n_scenarios,
                    categories=categories,
                    seed=seed
                )

                # Get pattern store
                store = get_pattern_store()

                # Check each scenario against pattern memory
                patterns_found = 0
                total_confidence = 0.0

                for scenario in scenarios:
                    intent = scenario.get("intent", "")
                    # Search for patterns matching this scenario
                    matches = store.search(intent=intent, limit=1, verify=False)
                    if matches:
                        patterns_found += 1
                        total_confidence += matches[0].success_rate()

                avg_confidence = total_confidence / patterns_found if patterns_found > 0 else 0.0
                coverage = get_category_coverage(scenarios)

                match_rate = round(patterns_found / len(scenarios), 3) if scenarios else 0

                # Generate guidance based on results
                if len(store) == 0:
                    guidance = (
                        "Pattern store is empty. Low match rate is expected. "
                        "Use gh_save_pattern after successful workflows to build knowledge."
                    )
                elif match_rate == 0:
                    guidance = (
                        f"No scenarios matched any of the {len(store)} patterns. This indicates "
                        "pattern trigger_intents don't align with generated scenarios. "
                        "Add patterns with broader trigger_intents for better coverage."
                    )
                elif match_rate < 0.2:
                    guidance = (
                        f"Low coverage ({match_rate*100:.0f}%). Pattern memory needs more patterns "
                        "for common scenarios. Use gh_reflect + gh_save_pattern after workflows."
                    )
                elif match_rate < 0.5:
                    guidance = (
                        f"Moderate coverage ({match_rate*100:.0f}%). Good progress. Continue adding "
                        "patterns for uncovered scenarios."
                    )
                else:
                    guidance = (
                        f"Good coverage ({match_rate*100:.0f}%). Pattern memory is well-populated."
                    )

                result = {
                    "success": True,
                    "data": {
                        "scenarios_run": len(scenarios),
                        "patterns_found": patterns_found,
                        "match_rate": match_rate,
                        "avg_confidence": round(avg_confidence, 3),
                        "category_coverage": coverage,
                        "total_patterns": len(store),
                        "guidance": guidance,
                    }
                }
            except Exception as e:
                import traceback
                result = {"success": False, "data": f"Scenario validation failed: {str(e)}", "traceback": traceback.format_exc()}

        case "gh_validate_latency":
            from rook.validation import generate_test_scenarios, benchmark_query_latency, check_latency_targets
            from rook.learning.pattern_store import get_pattern_store
            try:
                n_samples = arguments.get("n_samples", 100)
                p50_target = arguments.get("p50_target_ms", 10.0)
                p99_target = arguments.get("p99_target_ms", 50.0)

                # Generate scenarios for benchmarking
                scenarios = generate_test_scenarios(n_scenarios=n_samples, seed=42)

                # Get pattern store
                store = get_pattern_store()

                # Create query function
                def query_fn(intent, tool, params):
                    matches = store.search(intent=intent, limit=5, verify=False)
                    return {
                        "patterns": [{"id": m.pattern_id, "name": m.name} for m in matches],
                        "confidence": matches[0].success_rate() if matches else 0.0
                    }

                # Run benchmark
                stats = benchmark_query_latency(query_fn, scenarios, n_iterations=1)

                # Check targets
                passes, message = check_latency_targets(stats, p50_target, p99_target)

                result = {
                    "success": True,
                    "data": {
                        "n_samples": stats.n_samples,
                        "p50_ms": stats.p50_ms,
                        "p90_ms": stats.p90_ms,
                        "p99_ms": stats.p99_ms,
                        "mean_ms": stats.mean_ms,
                        "min_ms": stats.min_ms,
                        "max_ms": stats.max_ms,
                        "passes_targets": passes,
                        "message": message,
                    }
                }
            except Exception as e:
                import traceback
                result = {"success": False, "data": f"Latency benchmark failed: {str(e)}", "traceback": traceback.format_exc()}

        case "gh_validate_regression":
            from rook.learning.pattern_store import get_pattern_store
            try:
                store = get_pattern_store()

                # Detect regressions
                regressions = store.detect_regressions()

                # Get confidence stats
                confidence_stats = store.get_confidence_stats()

                result = {
                    "success": True,
                    "data": {
                        "total_patterns": len(store),
                        "degraded_count": len(regressions),
                        "degraded_patterns": regressions,
                        "confidence_stats": confidence_stats,
                    }
                }
            except Exception as e:
                import traceback
                result = {"success": False, "data": f"Regression check failed: {str(e)}", "traceback": traceback.format_exc()}

        case "gh_reflect":
            from rook.learning.gh_session_history import get_session_recorder
            from rook.learning.reflection import (
                detect_struggles,
                analyze_struggle,
                create_draft_pattern,
            )
            try:
                recorder = get_session_recorder()
                session_id = arguments.get("session_id")
                min_failures = arguments.get("min_failures", 2)
                use_dspy = arguments.get("use_dspy", True)

                # Get session entries
                if session_id:
                    # Load specific session from file
                    from rook.learning.gh_session_history import load_session
                    session_data = load_session(session_id)
                    if not session_data:
                        result = {"success": False, "data": f"Session not found: {session_id}"}
                    else:
                        entries = session_data.get("entries", [])
                        # Convert dicts to SessionEntry objects
                        from rook.learning.gh_session_history import SessionEntry
                        entries = [SessionEntry(**e) for e in entries]
                else:
                    # Use current session
                    current = await recorder.get_current()
                    if not current:
                        result = {"success": False, "data": "No active session"}
                    else:
                        session_id = current.get("session_id", "unknown")
                        # Get entries via get_history
                        from rook.learning.gh_session_history import SessionEntry
                        history = await recorder.get_history(offset=0, limit=10000)
                        entries = [SessionEntry(**e) for e in history.get("entries", [])]

                if "result" not in dir() or result is None:
                    # Detect struggles
                    struggles = detect_struggles(entries, min_failures=min_failures)

                    # Build drafts
                    drafts = []
                    for struggle in struggles:
                        reflection = analyze_struggle(struggle, use_dspy=use_dspy)
                        draft = create_draft_pattern(session_id, struggle, reflection)
                        drafts.append(draft)

                    # Store drafts in memory for gh_save_pattern
                    if not hasattr(recorder, "_draft_patterns"):
                        recorder._draft_patterns = {}
                    for draft in drafts:
                        recorder._draft_patterns[draft.draft_id] = draft

                    result = {
                        "success": True,
                        "data": {
                            "session_id": session_id,
                            "struggles_found": len(struggles),
                            "drafts": [d.to_dict() for d in drafts],
                            "message": (
                                f"Found {len(struggles)} learning opportunities. "
                                f"Use gh_save_pattern with draft_id to save patterns you want to keep."
                            ) if drafts else "No struggle sequences found in session."
                        }
                    }
            except Exception as e:
                import traceback
                result = {"success": False, "data": f"Reflection failed: {str(e)}", "traceback": traceback.format_exc()}

        case "gh_save_pattern":
            from rook.learning.gh_session_history import get_session_recorder
            from rook.learning.pattern_store import get_pattern_store
            try:
                draft_id = arguments.get("draft_id")
                modifications = arguments.get("modifications", {})

                if not draft_id:
                    result = {"success": False, "data": "Missing required parameter: draft_id"}
                else:
                    # Get draft from memory
                    recorder = get_session_recorder()
                    if not hasattr(recorder, "_draft_patterns") or draft_id not in recorder._draft_patterns:
                        result = {"success": False, "data": f"Draft not found: {draft_id}. Run gh_reflect first."}
                    else:
                        draft = recorder._draft_patterns[draft_id]
                        pattern = draft.pattern

                        # Apply modifications
                        if modifications.get("name"):
                            pattern.name = modifications["name"]
                        if modifications.get("solution_brief"):
                            pattern.solution_brief = modifications["solution_brief"]
                        if modifications.get("tags"):
                            pattern.tags = modifications["tags"]
                        if modifications.get("trigger_intents"):
                            pattern.trigger_intents = modifications["trigger_intents"]
                        if modifications.get("trigger_symptoms"):
                            pattern.trigger_symptoms = modifications["trigger_symptoms"]

                        # Save to pattern store
                        store = get_pattern_store()
                        store.add(pattern)

                        # Remove from drafts
                        del recorder._draft_patterns[draft_id]

                        result = {
                            "success": True,
                            "data": {
                                "pattern_id": pattern.pattern_id,
                                "pattern": pattern.to_dict(),
                                "message": f"Pattern '{pattern.name}' saved to memory. Available via gh_query_patterns."
                            }
                        }
            except Exception as e:
                import traceback
                result = {"success": False, "data": f"Save pattern failed: {str(e)}", "traceback": traceback.format_exc()}

        case "gh_extract_recipe":
            from rook.learning.recipe_extraction import extract_recipe
            from rook.learning.gh_session_history import get_session_recorder
            try:
                source_def = arguments.get("source_definition", "")
                use_dspy = arguments.get("use_dspy", True)

                # Get full canvas snapshot (replaces gh_query + N gh_connections calls)
                snapshot_result = await call_rhino("/gh/snapshot", "POST", {"include_data": False}, port=port)
                if not snapshot_result.get("success"):
                    result = {"success": False, "data": f"Failed to get canvas snapshot: {snapshot_result}"}
                else:
                    snapshot_data = snapshot_result.get("data", {})
                    if not isinstance(snapshot_data, dict):
                        result = {"success": False, "data": "Canvas snapshot returned an unexpected payload shape"}
                    else:
                        components = snapshot_data.get("components", [])

                        if not components:
                            result = {"success": False, "data": "No components on canvas to extract recipe from"}
                        else:
                            # Extract v2 recipe from snapshot
                            draft = extract_recipe(
                                snapshot=snapshot_data,
                                source_definition=source_def,
                                use_dspy=use_dspy,
                            )

                            # Apply overrides
                            if arguments.get("name"):
                                draft.suggested_name = arguments["name"]
                            if arguments.get("description"):
                                draft.description = arguments["description"]

                            # Store draft for later saving
                            recorder = get_session_recorder()
                            if not hasattr(recorder, "_draft_recipes"):
                                recorder._draft_recipes = {}
                            recorder._draft_recipes[draft.draft_id] = draft

                            result = {
                                "success": True,
                                "data": draft.to_dict(),
                            }
            except Exception as e:
                import traceback
                result = {"success": False, "data": f"Recipe extraction failed: {str(e)}", "traceback": traceback.format_exc()}

        case "gh_save_recipe":
            from rook.learning.gh_session_history import get_session_recorder
            from rook.learning.pattern_store import get_pattern_store
            from rook.learning.pattern_memory import PatternNote
            try:
                draft_id = arguments.get("draft_id")
                modifications = arguments.get("modifications", {})

                if not draft_id:
                    result = {"success": False, "data": "Missing required parameter: draft_id"}
                else:
                    # Get draft from memory
                    recorder = get_session_recorder()
                    if not hasattr(recorder, "_draft_recipes") or draft_id not in recorder._draft_recipes:
                        result = {"success": False, "data": f"Draft not found: {draft_id}. Run gh_extract_recipe first."}
                    else:
                        draft = recorder._draft_recipes[draft_id]

                        # Validate name is not empty
                        recipe_name = modifications.get("name") or draft.suggested_name
                        if not recipe_name:
                            result = {"success": False, "data": "Recipe must have a name. Provide modifications.name or ensure draft has suggested_name."}
                        else:
                            # Create PatternNote from draft
                            pattern = PatternNote(
                                name=recipe_name,
                                pattern_type="recipe",
                                solution_brief=modifications.get("description", draft.description),
                                components_needed=[c.get("name") or c.get("nick") or c.get("type", "") for c in draft.components],
                                trigger_intents=modifications.get("intents", draft.suggested_intents),
                                tags=modifications.get("tags", draft.detected_tags),
                                wiring=draft.wiring,
                                input_structure=draft.input_structure,
                                output_type=draft.output_type,
                                source_definition=draft.source_definition,
                                created_from="recipe_extraction",
                                schema_version=draft.schema_version,
                                graph=draft.graph,
                            )

                            # Save to pattern store
                            store = get_pattern_store()
                            store.add(pattern)

                            # Remove draft from memory
                            del recorder._draft_recipes[draft_id]

                            result = {
                                "success": True,
                                "data": {
                                    "pattern_id": pattern.pattern_id,
                                    "name": pattern.name,
                                    "pattern": pattern.to_dict(),
                                    "message": f"Recipe saved! Searchable via gh_query_patterns with intents: {pattern.trigger_intents}"
                                }
                            }
            except Exception as e:
                import traceback
                result = {"success": False, "data": f"Recipe save failed: {str(e)}", "traceback": traceback.format_exc()}

        case "gh_learn_canvas":
            from rook.learning.canvas_learner import learn_from_canvas
            try:
                learn_result = await learn_from_canvas(
                    call_rhino,
                    port=port,
                    name=arguments.get("name", ""),
                    description=arguments.get("description", ""),
                    tags=arguments.get("tags", []),
                    skip_recipe=arguments.get("skip_recipe", False),
                )
                result = {
                    "success": learn_result.get("errors", 0) == 0,
                    "data": learn_result,
                }
            except Exception as e:
                import traceback
                result = {"success": False, "data": f"Canvas learning failed: {str(e)}", "traceback": traceback.format_exc()}

        case "gh_replay_recipe":
            from rook.learning.pattern_store import get_pattern_store
            from rook.learning.recipe_extraction import recipe_to_edit
            try:
                pattern_id = arguments.get("pattern_id", "")
                if not pattern_id:
                    result = {"success": False, "data": "Missing required parameter: pattern_id"}
                else:
                    offset_x = arguments.get("offset_x", 0)
                    offset_y = arguments.get("offset_y", 0)

                    # Load recipe from pattern store
                    store = get_pattern_store()
                    pattern = store.get(pattern_id)

                    if not pattern:
                        result = {"success": False, "data": f"Pattern '{pattern_id}' not found"}
                    elif pattern.schema_version != "2.0" or not pattern.graph:
                        result = {"success": False, "data": f"Pattern '{pattern_id}' is not a v2 recipe (schema_version={pattern.schema_version})"}
                    else:
                        # Convert recipe graph to gh_edit document
                        edit_doc = recipe_to_edit(pattern.graph, offset=(offset_x, offset_y))

                        # Get current epoch from snapshot
                        snapshot_result = await call_rhino("/gh/snapshot", "POST", {"include_data": False}, port=port)
                        if not snapshot_result.get("success"):
                            result = {"success": False, "data": "Failed to get current canvas epoch"}
                        else:
                            snapshot_data = snapshot_result.get("data", {})
                            epoch = snapshot_data.get("epoch", 0)
                            edit_doc["epoch"] = epoch

                            # Submit to gh_edit
                            result = await call_rhino("/gh/edit", "POST", edit_doc, port=port)
                            result = apply_gh_edit_contract(result, strict_partial_success=True)

                            # Record to session history
                            if result.get("success") or result.get("partial_success"):
                                try:
                                    await _record_gh_to_session(
                                        action="gh_replay_recipe",
                                        params={
                                            "pattern_id": pattern_id,
                                            "pattern_name": pattern.name,
                                            "components_created_count": len(edit_doc.get("create", [])),
                                            "connections_made_count": len(edit_doc.get("connect", [])),
                                        },
                                        result=result,
                                        port=port,
                                        patterns_applied=[pattern_id],
                                    )
                                except Exception:
                                    pass  # Don't fail the replay if session recording fails
            except Exception as e:
                import traceback
                result = {"success": False, "data": f"Recipe replay failed: {str(e)}", "traceback": traceback.format_exc()}

        case "gh_migration_status":
            from rook.learning.pattern_store import get_pattern_store
            try:
                store = get_pattern_store()
                show_remaining = arguments.get("show_remaining", False)

                recipes = [p for p in store.patterns.values() if p.pattern_type == "recipe"]
                v1 = [p for p in recipes if p.schema_version != "2.0"]
                v2 = [p for p in recipes if p.schema_version == "2.0"]

                data = {
                    "total_recipes": len(recipes),
                    "v1_count": len(v1),
                    "v2_count": len(v2),
                    "progress_pct": round(len(v2) / max(len(recipes), 1) * 100, 1),
                }

                if show_remaining:
                    data["remaining"] = [
                        {"id": p.pattern_id, "name": p.name, "source": p.source_definition}
                        for p in sorted(v1, key=lambda x: x.name)
                    ]

                result = {"success": True, "data": data}
            except Exception as e:
                import traceback
                result = {"success": False, "data": f"Migration status failed: {str(e)}", "traceback": traceback.format_exc()}

        case "gh_upgrade_recipe":
            from rook.learning.pattern_store import get_pattern_store
            from rook.learning.recipe_extraction import extract_recipe_v2, merge_v2_into_pattern
            import copy
            try:
                pattern_id = arguments.get("pattern_id", "")
                if not pattern_id:
                    result = {"success": False, "data": "Missing required parameter: pattern_id"}
                else:
                    store = get_pattern_store()
                    pattern = store.get(pattern_id)

                    if not pattern:
                        result = {"success": False, "data": f"Pattern '{pattern_id}' not found"}
                    elif pattern.pattern_type != "recipe":
                        result = {"success": False, "data": f"Pattern '{pattern_id}' is not a recipe (type={pattern.pattern_type})"}
                    elif pattern.schema_version == "2.0":
                        result = {"success": False, "data": f"Pattern '{pattern_id}' is already v2 (schema_version=2.0)"}
                    else:
                        old_component_count = len(pattern.components_needed)

                        # Snapshot current canvas
                        snapshot_result = await call_rhino("/gh/snapshot", "POST", {"include_data": False}, port=port)
                        if not snapshot_result.get("success"):
                            result = {"success": False, "data": f"Failed to get canvas snapshot: {snapshot_result}"}
                        else:
                            snapshot_data = snapshot_result.get("data", {})
                            if not isinstance(snapshot_data, dict):
                                result = {"success": False, "data": "Canvas snapshot returned an unexpected payload shape"}
                            else:
                                components = snapshot_data.get("components", [])

                                if not components:
                                    result = {"success": False, "data": "No components on canvas. Open the source .gh file first."}
                                else:
                                    # Extract v2 from snapshot (skip DSPy — we keep existing metadata)
                                    draft = extract_recipe_v2(snapshot_data, source_definition=pattern.source_definition, use_dspy=False)

                                    # Work on a copy so store stays consistent if update() fails
                                    upgraded = copy.deepcopy(pattern)

                                    # Merge: replace only recipe fields (shared with tests)
                                    merge_v2_into_pattern(upgraded, draft)

                                    # Add evolution entry
                                    from datetime import datetime
                                    upgraded.evolution_history.append({
                                        "date": datetime.utcnow().isoformat() + "Z",
                                        "trigger": "v2_migration",
                                        "changes": f"Upgraded from v1 wiring to v2 graph format. Components: {old_component_count} -> {len(draft.components)}, Flows: {len(draft.graph.get('flows', []))}",
                                    })

                                    # Save back (same pattern_id, overwrites)
                                    store.update(upgraded)

                                    result = {
                                        "success": True,
                                        "data": {
                                            "pattern_id": upgraded.pattern_id,
                                            "name": upgraded.name,
                                            "old_component_count": old_component_count,
                                            "new_component_count": len(draft.components),
                                            "flow_count": len(draft.graph.get("flows", [])),
                                            "links_preserved": len(upgraded.links),
                                            "schema_version": "2.0",
                                            "message": f"Upgraded '{upgraded.name}' to v2. {len(upgraded.links)} links preserved.",
                                        },
                                    }
            except Exception as e:
                import traceback
                result = {"success": False, "data": f"Recipe upgrade failed: {str(e)}", "traceback": traceback.format_exc()}

        case "gh_explore_component":
            from rook.learning.gh_knowledge import gh_build_knowledge, gh_reload_knowledge

            guid = arguments.get("guid")
            instance_guid = arguments.get("instanceGuid")
            save = arguments.get("save", True)
            comp_result = None

            try:
                # Step 1: Get or create component on canvas
                if instance_guid:
                    # Use existing component
                    comp_result = await call_rhino("/gh/component", "GET", {"guid": instance_guid}, port=port)
                elif guid:
                    # Create component first
                    create_result = await call_rhino("/gh/create-component", "POST", {"guid": guid, "x": 100, "y": 100}, port=port)
                    if not create_result.get("success"):
                        result = {"success": False, "data": f"Failed to create component: {create_result.get('data')}"}
                    else:
                        # Note: Response uses lowercase "guid" for instance GUID
                        instance_guid = create_result.get("data", {}).get("guid")
                        comp_result = await call_rhino("/gh/component", "GET", {"guid": instance_guid}, port=port)
                else:
                    result = {"success": False, "data": "Must provide either guid or instanceGuid"}

                if comp_result and comp_result.get("success"):
                    component_info = comp_result.get("data", {})

                    # Map PascalCase keys from C# to camelCase for gh_build_knowledge
                    if "Category" in component_info and "category" not in component_info:
                        component_info["category"] = component_info["Category"]
                    if "SubCategory" in component_info and "subCategory" not in component_info:
                        component_info["subCategory"] = component_info["SubCategory"]
                    if "NickName" in component_info and "nickName" not in component_info:
                        component_info["nickName"] = component_info["NickName"]

                    # Step 1b: Enrich with description from batch-component-info (proxy metadata)
                    if guid:
                        try:
                            batch_resp = await call_rhino(
                                "/gh/batch-component-info", "POST",
                                {"guids": [guid]}, port=port
                            )
                            if batch_resp.get("success"):
                                batch_results = batch_resp.get("data", {}).get("Results", [])
                                if batch_results and not batch_results[0].get("Error"):
                                    proxy_data = batch_results[0]
                                    component_info["description"] = proxy_data.get("Description", "")
                                    component_info["sdk_category"] = proxy_data.get("Category", "")
                                    component_info["sdk_subcategory"] = proxy_data.get("SubCategory", "")
                        except Exception:
                            pass  # Description enrichment is best-effort

                    # Step 2: Build knowledge entry (pass original component GUID, not instance GUID)
                    build_result = gh_build_knowledge(component_info, component_guid=guid, save=save)

                    # Step 3: Reload knowledge if saved
                    if save and build_result.get("saved"):
                        gh_reload_knowledge()

                    result = {
                        "success": True,
                        "data": {
                            "message": f"Explored {build_result['entry'].get('name')} - {'saved to knowledge' if build_result.get('saved') else 'not saved'}",
                            "guid": build_result.get("guid"),
                            "entry": build_result.get("entry"),
                            "saved": build_result.get("saved"),
                            "source": "knowledge" if build_result.get("saved") else "exploration"
                        }
                    }
                elif comp_result:
                    result = {"success": False, "data": f"Failed to get component info: {comp_result.get('data')}"}

            except Exception as e:
                result = {"success": False, "data": f"Exploration failed: {str(e)}"}

        case "gh_explore_deep":
            from rook.learning.gh_knowledge import gh_build_knowledge, gh_reload_knowledge, get_knowledge_builder

            component_guid = arguments.get("guid")
            save = arguments.get("save", True)
            cleanup = arguments.get("cleanup", True)

            if not component_guid:
                result = {"success": False, "data": "Missing required parameter: guid"}
            else:
                created_objects = []  # Track for cleanup
                exploration_data = {
                    "guid": component_guid,
                    "params": {},
                    "data_structures": {},
                    "contexts": {},
                    "errors": [],
                    "runtime_messages": [],
                }

                try:
                    # Helper to unwrap responses - some endpoints wrap with {success, data}, some don't
                    def unwrap(resp: dict) -> dict:
                        if "success" in resp and "data" in resp:
                            return resp.get("data", {})
                        return resp

                    # Step 1: Create the component
                    base_x, base_y = 300, 200
                    raw_result = await call_rhino("/gh/create-component", "POST", {
                        "guid": component_guid, "x": base_x, "y": base_y
                    }, port=port)
                    create_result = unwrap(raw_result)

                    if not create_result.get("created"):
                        result = {"success": False, "data": f"Failed to create component: {create_result}"}
                    else:
                        instance_guid = create_result.get("guid")
                        created_objects.append(instance_guid)
                        comp_info = create_result
                        comp_name = comp_info.get("name", "Unknown")

                        # Step 2: Extract params from create response
                        params_data = comp_info.get("params", {})
                        input_list = params_data.get("inputs", [])
                        output_list = params_data.get("outputs", [])

                        # Build params dict
                        inputs = {}
                        outputs = {}
                        for p in input_list:
                            nick = p.get("nickName", p.get("name", "?"))
                            inputs[nick] = p.get("typeName", "")
                        for p in output_list:
                            nick = p.get("nickName", p.get("name", "?"))
                            outputs[nick] = p.get("typeName", "")
                        exploration_data["params"] = {"inputs": inputs, "outputs": outputs}

                        # Step 3: Create test inputs based on param types
                        input_x = base_x - 200
                        wired_inputs = []
                        for i, param in enumerate(input_list):
                            nick = param.get("nickName", "")
                            type_name = param.get("typeName", "").lower()
                            input_y = base_y + (i * 80)
                            print(f"DEBUG: Processing input {i}: nick='{nick}', type_name='{type_name}'")

                            # Create appropriate input based on type
                            # NOTE: Check point BEFORE int because "point" contains "int"
                            if "point" in type_name:
                                # Create Construct Point with sliders for X, Y, Z
                                # Use offset values for multiple point inputs (0, 5, 10, etc.)
                                point_offset = i * 5  # Offset each point

                                # Create Construct Point component
                                pt_result = unwrap(await call_rhino("/gh/create-component", "POST", {
                                    "guid": "3581f42a-9592-4549-bd6b-1c0fc39d067b",  # Construct Point
                                    "x": input_x - 100, "y": input_y
                                }, port=port))
                                if pt_result.get("created"):
                                    pt_guid = pt_result.get("guid")
                                    created_objects.append(pt_guid)

                                    # Create sliders for X, Y, Z with offset values
                                    for coord_idx, (coord_name, coord_val) in enumerate([("X", point_offset), ("Y", 0), ("Z", 0)]):
                                        coord_slider = unwrap(await call_rhino("/gh/create-slider", "POST", {
                                            "value": coord_val, "min": -10, "max": 20,
                                            "x": input_x - 250, "y": input_y + (coord_idx * 30)
                                        }, port=port))
                                        if coord_slider.get("created"):
                                            coord_slider_guid = coord_slider.get("guid")
                                            created_objects.append(coord_slider_guid)
                                            await call_rhino("/gh/connect", "POST", {
                                                "sourceGuid": coord_slider_guid,
                                                "targetGuid": pt_guid,
                                                "targetParam": coord_name
                                            }, port=port)

                                    # Wire Construct Point to target
                                    wire_result = unwrap(await call_rhino("/gh/connect", "POST", {
                                        "sourceGuid": pt_guid,
                                        "sourceParam": "Pt",
                                        "targetGuid": instance_guid,
                                        "targetParam": nick
                                    }, port=port))
                                    if wire_result.get("connected"):
                                        wired_inputs.append({"param": nick, "type": "point", "guid": pt_guid})

                            elif "plane" in type_name:
                                # Create XY Plane component (no inputs needed)
                                plane_result = unwrap(await call_rhino("/gh/create-component", "POST", {
                                    "guid": "17b7152b-d30d-4d50-b9ef-c9fe25576fc2",  # XY Plane
                                    "x": input_x, "y": input_y
                                }, port=port))
                                if plane_result.get("created"):
                                    plane_guid = plane_result.get("guid")
                                    created_objects.append(plane_guid)

                                    # Wire XY Plane to target
                                    wire_result = unwrap(await call_rhino("/gh/connect", "POST", {
                                        "sourceGuid": plane_guid,
                                        "sourceParam": "P",
                                        "targetGuid": instance_guid,
                                        "targetParam": nick
                                    }, port=port))
                                    if wire_result.get("connected"):
                                        wired_inputs.append({"param": nick, "type": "plane", "guid": plane_guid})

                            elif "vector" in type_name:
                                # Create Unit Z component with factor slider
                                print(f"DEBUG: Creating Unit Z for vector input '{nick}', type_name='{type_name}'")
                                vec_result = unwrap(await call_rhino("/gh/create-component", "POST", {
                                    "guid": "9103c240-a6a9-4223-9b42-dbd19bf38e2b",  # Unit Z
                                    "x": input_x, "y": input_y
                                }, port=port))
                                print(f"DEBUG: vec_result = {vec_result}")
                                if vec_result.get("created"):
                                    vec_guid = vec_result.get("guid")
                                    created_objects.append(vec_guid)

                                    # Create slider for factor
                                    factor_slider = unwrap(await call_rhino("/gh/create-slider", "POST", {
                                        "value": 1, "min": 0, "max": 10,
                                        "x": input_x - 150, "y": input_y
                                    }, port=port))
                                    if factor_slider.get("created"):
                                        factor_guid = factor_slider.get("guid")
                                        created_objects.append(factor_guid)
                                        await call_rhino("/gh/connect", "POST", {
                                            "sourceGuid": factor_guid,
                                            "targetGuid": vec_guid,
                                            "targetParam": "F"
                                        }, port=port)

                                    # Wire Unit Z to target
                                    wire_result = unwrap(await call_rhino("/gh/connect", "POST", {
                                        "sourceGuid": vec_guid,
                                        "sourceParam": "V",
                                        "targetGuid": instance_guid,
                                        "targetParam": nick
                                    }, port=port))
                                    if wire_result.get("connected"):
                                        wired_inputs.append({"param": nick, "type": "vector", "guid": vec_guid})

                            elif "domain" in type_name:
                                # Create Construct Domain component with sliders for A (start) and B (end)
                                print(f"DEBUG: Creating Construct Domain for domain input '{nick}', type_name='{type_name}'")
                                dom_result = unwrap(await call_rhino("/gh/create-component", "POST", {
                                    "guid": "d1a28e95-cf96-4936-bf34-8bf142d731bf",  # Construct Domain
                                    "x": input_x, "y": input_y
                                }, port=port))
                                print(f"DEBUG: dom_result = {dom_result}")
                                if dom_result.get("created"):
                                    dom_guid = dom_result.get("guid")
                                    created_objects.append(dom_guid)

                                    # Create sliders for A (start=0) and B (end=10)
                                    for dom_idx, (dom_name, dom_val) in enumerate([("A", 0), ("B", 10)]):
                                        dom_slider = unwrap(await call_rhino("/gh/create-slider", "POST", {
                                            "value": dom_val, "min": -10, "max": 20,
                                            "x": input_x - 150, "y": input_y + (dom_idx * 30)
                                        }, port=port))
                                        if dom_slider.get("created"):
                                            dom_slider_guid = dom_slider.get("guid")
                                            created_objects.append(dom_slider_guid)
                                            await call_rhino("/gh/connect", "POST", {
                                                "sourceGuid": dom_slider_guid,
                                                "targetGuid": dom_guid,
                                                "targetParam": dom_name
                                            }, port=port)

                                    # Wire Construct Domain to target
                                    wire_result = unwrap(await call_rhino("/gh/connect", "POST", {
                                        "sourceGuid": dom_guid,
                                        "sourceParam": "I",
                                        "targetGuid": instance_guid,
                                        "targetParam": nick
                                    }, port=port))
                                    if wire_result.get("connected"):
                                        wired_inputs.append({"param": nick, "type": "domain", "guid": dom_guid})

                            elif "number" in type_name or "integer" in type_name:
                                # Create slider for number/integer inputs
                                slider_result = unwrap(await call_rhino("/gh/create-slider", "POST", {
                                    "value": 5, "min": 0, "max": 10,
                                    "x": input_x, "y": input_y
                                }, port=port))
                                if slider_result.get("created"):
                                    slider_guid = slider_result.get("guid")
                                    created_objects.append(slider_guid)
                                    # Wire it
                                    wire_result = unwrap(await call_rhino("/gh/connect", "POST", {
                                        "sourceGuid": slider_guid,
                                        "targetGuid": instance_guid,
                                        "targetParam": nick
                                    }, port=port))
                                    if wire_result.get("connected"):
                                        wired_inputs.append({"param": nick, "type": "slider", "guid": slider_guid})

                            elif "bool" in type_name:
                                # Create Boolean Toggle for boolean inputs
                                print(f"DEBUG: Creating Boolean Toggle for boolean input '{nick}', type_name='{type_name}'")
                                toggle_result = unwrap(await call_rhino("/gh/create-component", "POST", {
                                    "guid": "2e78987b-9dfb-42a2-8b76-3923ac8bd91a",  # Boolean Toggle
                                    "x": input_x, "y": input_y
                                }, port=port))
                                if toggle_result.get("created"):
                                    toggle_guid = toggle_result.get("guid")
                                    created_objects.append(toggle_guid)
                                    # Wire it
                                    wire_result = unwrap(await call_rhino("/gh/connect", "POST", {
                                        "sourceGuid": toggle_guid,
                                        "targetGuid": instance_guid,
                                        "targetParam": nick
                                    }, port=port))
                                    if wire_result.get("connected"):
                                        wired_inputs.append({"param": nick, "type": "boolean", "guid": toggle_guid})

                            elif "curve" in type_name:
                                # Create Circle component as test curve input
                                print(f"DEBUG: Creating Circle for curve input '{nick}', type_name='{type_name}'")
                                circle_result = unwrap(await call_rhino("/gh/create-component", "POST", {
                                    "guid": "807b86e3-be8d-4970-92b5-f8cdcb45b06b",  # Circle (Curve/Primitive)
                                    "x": input_x, "y": input_y
                                }, port=port))
                                if circle_result.get("created"):
                                    circle_guid = circle_result.get("guid")
                                    created_objects.append(circle_guid)
                                    # Wire Circle output C to target
                                    wire_result = unwrap(await call_rhino("/gh/connect", "POST", {
                                        "sourceGuid": circle_guid,
                                        "sourceParam": "C",
                                        "targetGuid": instance_guid,
                                        "targetParam": nick
                                    }, port=port))
                                    if wire_result.get("connected"):
                                        wired_inputs.append({"param": nick, "type": "curve", "guid": circle_guid})

                            elif "surface" in type_name:
                                # Create Sphere component as test surface input
                                print(f"DEBUG: Creating Sphere for surface input '{nick}', type_name='{type_name}'")
                                sphere_result = unwrap(await call_rhino("/gh/create-component", "POST", {
                                    "guid": "dabc854d-f50e-408a-b001-d043c7de151d",  # Sphere (Surface/Primitive)
                                    "x": input_x, "y": input_y
                                }, port=port))
                                if sphere_result.get("created"):
                                    sphere_guid = sphere_result.get("guid")
                                    created_objects.append(sphere_guid)
                                    # Wire Sphere output S to target
                                    wire_result = unwrap(await call_rhino("/gh/connect", "POST", {
                                        "sourceGuid": sphere_guid,
                                        "sourceParam": "S",
                                        "targetGuid": instance_guid,
                                        "targetParam": nick
                                    }, port=port))
                                    if wire_result.get("connected"):
                                        wired_inputs.append({"param": nick, "type": "surface", "guid": sphere_guid})

                            elif "brep" in type_name:
                                # Create Quad Sphere (closed brep) as test brep input
                                print(f"DEBUG: Creating Quad Sphere for brep input '{nick}', type_name='{type_name}'")
                                qsphere_result = unwrap(await call_rhino("/gh/create-component", "POST", {
                                    "guid": "361790d6-9d66-4808-8c5a-8de9c218c227",  # Quad Sphere (closed brep)
                                    "x": input_x, "y": input_y
                                }, port=port))
                                if qsphere_result.get("created"):
                                    qsphere_guid = qsphere_result.get("guid")
                                    created_objects.append(qsphere_guid)
                                    # Wire Quad Sphere output S to target
                                    wire_result = unwrap(await call_rhino("/gh/connect", "POST", {
                                        "sourceGuid": qsphere_guid,
                                        "sourceParam": "S",
                                        "targetGuid": instance_guid,
                                        "targetParam": nick
                                    }, port=port))
                                    if wire_result.get("connected"):
                                        wired_inputs.append({"param": nick, "type": "brep", "guid": qsphere_guid})

                            elif "geometry" in type_name or "goo" in type_name:
                                # Create Circle as generic geometry input (curves are commonly accepted)
                                print(f"DEBUG: Creating Circle for geometry input '{nick}', type_name='{type_name}'")
                                geom_result = unwrap(await call_rhino("/gh/create-component", "POST", {
                                    "guid": "807b86e3-be8d-4970-92b5-f8cdcb45b06b",  # Circle (generic geometry)
                                    "x": input_x, "y": input_y
                                }, port=port))
                                if geom_result.get("created"):
                                    geom_guid = geom_result.get("guid")
                                    created_objects.append(geom_guid)
                                    # Wire Circle output C to target
                                    wire_result = unwrap(await call_rhino("/gh/connect", "POST", {
                                        "sourceGuid": geom_guid,
                                        "sourceParam": "C",
                                        "targetGuid": instance_guid,
                                        "targetParam": nick
                                    }, port=port))
                                    if wire_result.get("connected"):
                                        wired_inputs.append({"param": nick, "type": "geometry", "guid": geom_guid})

                        # Step 4: Solve and inspect outputs
                        await call_rhino("/gh/solve", "POST", {}, port=port)
                        await asyncio.sleep(0.3)  # Wait for solution to complete

                        # Inspect each output
                        for param in output_list:
                            nick = param.get("nickName", "")
                            inspect_result = unwrap(await call_rhino("/gh/inspect-output", "GET", {
                                "guid": instance_guid, "param": nick
                            }, port=port))
                            if inspect_result.get("param_name") or inspect_result.get("structure"):
                                exploration_data["data_structures"][nick] = {
                                    "structure": inspect_result.get("structure", "unknown"),
                                    "path_count": inspect_result.get("path_count", 0),
                                    "data_count": inspect_result.get("data_count", 0),
                                }

                        # Step 5: Test with list input (Series) if we wired a slider
                        if wired_inputs:
                            # Find a wired slider
                            slider_info = next((w for w in wired_inputs if w["type"] == "slider"), None)
                            if slider_info:
                                # Create Series to replace slider
                                series_result = unwrap(await call_rhino("/gh/create-component", "POST", {
                                    "guid": "e64c5fb1-845c-4ab1-8911-5f338516ba67",  # Series GUID
                                    "x": input_x - 100, "y": base_y
                                }, port=port))
                                if series_result.get("created"):
                                    series_guid = series_result.get("guid")
                                    created_objects.append(series_guid)

                                    # Disconnect slider, connect series
                                    await call_rhino("/gh/disconnect", "POST", {
                                        "sourceGuid": slider_info["guid"],
                                        "targetGuid": instance_guid,
                                        "targetParam": slider_info["param"]
                                    }, port=port)
                                    await call_rhino("/gh/connect", "POST", {
                                        "sourceGuid": series_guid,
                                        "sourceParam": "S",
                                        "targetGuid": instance_guid,
                                        "targetParam": slider_info["param"]
                                    }, port=port)

                                    # Solve again
                                    await call_rhino("/gh/solve", "POST", {}, port=port)
                                    await asyncio.sleep(0.3)  # Wait for solution to complete

                                    # Inspect output with list input
                                    for param in output_list:
                                        nick = param.get("nickName", "")
                                        inspect_result = unwrap(await call_rhino("/gh/inspect-output", "GET", {
                                            "guid": instance_guid, "param": nick
                                        }, port=port))
                                        if inspect_result.get("param_name") or inspect_result.get("structure"):
                                            list_structure = inspect_result.get("structure", "unknown")
                                            # Record list behavior context
                                            single_structure = exploration_data["data_structures"].get(nick, {}).get("structure", "unknown")
                                            if single_structure == "single" and list_structure == "list":
                                                exploration_data["contexts"]["list_behavior"] = f"Broadcasts: single input → single output, list input → list output"
                                            elif single_structure == "single" and list_structure == "single":
                                                exploration_data["contexts"]["list_behavior"] = f"Does not broadcast: list input produces single output (aggregates)"

                        # Step 6: Get runtime messages via gh_errors (more reliable than runtimeMessages)
                        errors_response = unwrap(await call_rhino("/gh/errors", "GET", {}, port=port))
                        if errors_response:
                            # Find errors/warnings for our specific component
                            all_errors = errors_response.get("errors", []) + errors_response.get("warnings", [])
                            for comp_entry in all_errors:
                                if comp_entry.get("guid") == instance_guid:
                                    # Found our component - extract messages
                                    comp_errors = comp_entry.get("errors", [])
                                    comp_warnings = comp_entry.get("warnings", [])
                                    if comp_errors or comp_warnings:
                                        exploration_data["runtime_messages"] = {
                                            "Errors": comp_errors,
                                            "Warnings": comp_warnings
                                        }
                                    break

                        # Step 7: Build rich knowledge entry
                        builder = get_knowledge_builder()

                        # Determine family
                        comp_type = comp_info.get("type", "").lower()
                        if "sphere" in comp_type or "cylinder" in comp_type or "cone" in comp_type or "box" in comp_type:
                            family = "primitives"
                        elif "slider" in comp_type or "panel" in comp_type:
                            family = "input"
                        elif "addition" in comp_type or "subtraction" in comp_type or "multiplication" in comp_type:
                            family = "math"
                        elif "curve" in comp_type or "line" in comp_type or "circle" in comp_type:
                            family = "curves"
                        elif "loft" in comp_type or "sweep" in comp_type or "extrude" in comp_type:
                            family = "surface_ops"
                        elif "graft" in comp_type or "flatten" in comp_type:
                            family = "tree_operations"
                        else:
                            family = "unknown"

                        # Build quick description
                        input_names = list(inputs.keys())[:3]
                        output_names = list(outputs.keys())[:2]
                        quick = f"{comp_name} | {', '.join(input_names)} → {', '.join(output_names)}"

                        # Build contexts from exploration
                        contexts = {}
                        if exploration_data["contexts"].get("list_behavior"):
                            contexts["data_flow"] = exploration_data["contexts"]["list_behavior"]

                        # Add data structure info to contexts
                        structures = exploration_data["data_structures"]
                        if structures:
                            struct_desc = ", ".join([f"{k}: {v.get('structure', '?')}" for k, v in structures.items()])
                            contexts["output_structure"] = f"Default output: {struct_desc}"

                        # Build errors string from runtime messages
                        errors_str = None
                        if exploration_data.get("runtime_messages"):
                            msgs = exploration_data["runtime_messages"]
                            error_list = msgs.get("Errors", []) if isinstance(msgs, dict) else []
                            warning_list = msgs.get("Warnings", []) if isinstance(msgs, dict) else []
                            all_msgs = []
                            if error_list:
                                all_msgs.extend([f"ERROR: {e}" for e in error_list])
                            if warning_list:
                                all_msgs.extend([f"WARNING: {w}" for w in warning_list])
                            if all_msgs:
                                errors_str = " | ".join(all_msgs)

                        entry = builder.build_entry(
                            guid=component_guid,
                            name=comp_name,
                            family=family,
                            params=exploration_data["params"],
                            quick=quick,
                            contexts=contexts if contexts else None,
                            errors=errors_str,
                        )

                        # Save if requested
                        saved = False
                        if save:
                            saved = builder.save_entry(component_guid, entry)
                            builder.ensure_sparse_entry(
                                guid=component_guid,
                                name=comp_name,
                                family=family,
                                nickName=comp_info.get("nickName", comp_name[:6])
                            )
                            if saved:
                                gh_reload_knowledge()

                        # Step 8: Cleanup if requested
                        if cleanup and created_objects:
                            for obj_guid in created_objects:
                                await call_rhino("/gh/delete", "POST", {"guids": [obj_guid]}, port=port)

                        result = {
                            "success": True,
                            "data": {
                                "message": f"Deep explored {comp_name} - {'saved to knowledge' if saved else 'not saved'}",
                                "guid": component_guid,
                                "entry": entry,
                                "exploration": {
                                    "inputs_wired": len(wired_inputs),
                                    "outputs_inspected": len(exploration_data["data_structures"]),
                                    "contexts_discovered": len(contexts),
                                    "list_behavior_tested": "list_behavior" in exploration_data["contexts"],
                                },
                                "saved": saved,
                            }
                        }

                except Exception as e:
                    # Cleanup on error
                    if cleanup and created_objects:
                        for obj_guid in created_objects:
                            try:
                                await call_rhino("/gh/delete", "POST", {"guids": [obj_guid]}, port=port)
                            except:
                                pass
                    result = {"success": False, "data": f"Deep exploration failed: {str(e)}"}

        case "gh_investigate":
            # Hypothesis-driven investigation for self-reflective learning
            import uuid
            from datetime import datetime
            from pathlib import Path

            component_guid = arguments.get("guid")
            hypothesis = arguments.get("hypothesis", "")
            config = arguments.get("config", {})
            intent = arguments.get("intent", "")
            attempt = arguments.get("attempt", 1)
            previous_obs_id = arguments.get("previousObservationId")
            cleanup = arguments.get("cleanup", True)

            # Validate hypothesis is meaningful
            if not hypothesis or len(hypothesis.strip()) < 10:
                result = {
                    "success": False,
                    "data": "hypothesis must be meaningful (at least 10 chars). Explain WHY this config might work."
                }
            elif not component_guid:
                result = {"success": False, "data": "Missing required parameter: guid"}
            elif not config:
                result = {"success": False, "data": "Missing required parameter: config"}
            elif not intent:
                result = {"success": False, "data": "Missing required parameter: intent"}
            else:
                try:
                    # Load observations file
                    obs_file = resolve_writable_knowledge_path("gh", "gh_observations.json")
                    obs_read_path = obs_file if obs_file.exists() else resolve_readable_knowledge_path("gh", "gh_observations.json")

                    if obs_read_path.exists():
                        with open(obs_read_path, "r") as f:
                            observations_data = json.load(f)
                    else:
                        observations_data = {
                            "version": "1.0",
                            "description": "Investigation observations for GH components",
                            "observations": {}
                        }

                    # Generate observation ID
                    obs_id = f"gh_obs_{uuid.uuid4().hex[:12]}"

                    # Get component info from library
                    lib_result = await call_rhino("/gh/library", "POST", {"search": component_guid}, port=port)
                    component_name = "Unknown"
                    if lib_result.get("components"):
                        for comp in lib_result["components"]:
                            if comp.get("guid") == component_guid:
                                component_name = comp.get("name", "Unknown")
                                break

                    # Create session ID based on date and component
                    session_id = f"{component_name.lower()}_investigation_{datetime.now().strftime('%Y%m%d')}"

                    created_objects = []

                    # Create the component
                    create_result = await call_rhino("/gh/create-component", "POST", {
                        "guid": component_guid,
                        "x": 300,
                        "y": 100
                    }, port=port)

                    # Response may have "created" or "success", and guid may be at top level or in "data"
                    is_created = create_result.get("created") or create_result.get("success")
                    comp_instance = create_result.get("guid") or (create_result.get("data", {}).get("guid") if isinstance(create_result.get("data"), dict) else None)

                    if not is_created or not comp_instance:
                        result = {"success": False, "data": f"Failed to create component: {create_result}"}
                    else:
                        created_objects.append(comp_instance)

                        # Get component details for wiring (use GET with guid query param)
                        comp_details_raw = await call_rhino("/gh/component", "GET", {"guid": comp_instance}, port=port)
                        # Unwrap the {"success": ..., "data": ...} structure - always take data if present
                        if "data" in comp_details_raw and isinstance(comp_details_raw["data"], dict):
                            comp_details = comp_details_raw["data"]
                        elif "data" in comp_details_raw:
                            # data might be an error string
                            comp_details = {"error": comp_details_raw["data"]}
                        else:
                            comp_details = comp_details_raw
                        # Use nickName as key since that's what users typically use (E, C, R, etc.)
                        # Note: key is "inputs" (plural)
                        input_list = comp_details.get("params", {}).get("inputs", []) if isinstance(comp_details, dict) else []
                        inputs = {p.get("nickName", p.get("name", "")): p for p in input_list}

                        # Debug info
                        debug_info = {
                            "comp_instance": comp_instance,
                            "comp_details_raw_data": str(comp_details_raw.get("data", "N/A"))[:200],
                            "comp_details_keys": list(comp_details.keys()) if isinstance(comp_details, dict) else str(type(comp_details)),
                            "input_list_len": len(input_list),
                            "inputs_keys": list(inputs.keys()),
                            "config_keys": list(config.keys())
                        }

                        wired_inputs = []
                        input_values = {}

                        # Wire inputs according to config
                        for param_name, param_config in config.items():
                            if param_name not in inputs:
                                continue

                            param_type = param_config.get("type", "").lower()
                            value = param_config.get("value")
                            source_guid = param_config.get("source_guid")

                            # If source_guid provided, connect directly
                            if source_guid:
                                await call_rhino("/gh/connect", "POST", {
                                    "sourceGuid": source_guid,
                                    "targetGuid": comp_instance,
                                    "targetParam": param_name
                                }, port=port)
                                wired_inputs.append(param_name)
                                input_values[param_name] = {"source": source_guid}
                            else:
                                # Create source component based on type
                                source_x = 100
                                source_y = 100 + len(created_objects) * 80

                                if param_type in ("integer", "int"):
                                    slider = await call_rhino("/gh/create-slider", "POST", {
                                        "nickname": param_name,
                                        "min": value - 10 if value is not None else -10,
                                        "max": value + 10 if value is not None else 10,
                                        "value": value if value is not None else 0,
                                        "type": "integer",
                                        "x": source_x, "y": source_y
                                    }, port=port)
                                    # Extract guid - may be at top level or in "data"
                                    slider_guid = slider.get("guid") or (slider.get("data", {}).get("guid") if isinstance(slider.get("data"), dict) else None)
                                    debug_info["slider_response"] = str(slider)[:300]
                                    debug_info["slider_guid"] = slider_guid
                                    if slider_guid:
                                        created_objects.append(slider_guid)
                                        connect_result = await call_rhino("/gh/connect", "POST", {
                                            "sourceGuid": slider_guid,
                                            "targetGuid": comp_instance,
                                            "targetParam": param_name
                                        }, port=port)
                                        debug_info["connect_result"] = str(connect_result)[:300]
                                        wired_inputs.append(param_name)
                                        input_values[param_name] = {"type": "integer", "value": value}

                                elif param_type in ("number", "float", "double"):
                                    slider = await call_rhino("/gh/create-slider", "POST", {
                                        "nickname": param_name,
                                        "min": value - 10 if value is not None else -10,
                                        "max": value + 10 if value is not None else 10,
                                        "value": value if value is not None else 0,
                                        "type": "float",
                                        "x": source_x, "y": source_y
                                    }, port=port)
                                    # Extract guid - may be at top level or in "data"
                                    slider_guid = slider.get("guid") or (slider.get("data", {}).get("guid") if isinstance(slider.get("data"), dict) else None)
                                    if slider_guid:
                                        created_objects.append(slider_guid)
                                        await call_rhino("/gh/connect", "POST", {
                                            "sourceGuid": slider_guid,
                                            "targetGuid": comp_instance,
                                            "targetParam": param_name
                                        }, port=port)
                                        wired_inputs.append(param_name)
                                        input_values[param_name] = {"type": "number", "value": value}

                                elif param_type == "boolean":
                                    panel = await call_rhino("/gh/create-panel", "POST", {
                                        "content": "true" if value else "false",
                                        "x": source_x, "y": source_y
                                    }, port=port)
                                    # Extract guid - may be at top level or in "data"
                                    panel_guid = panel.get("guid") or (panel.get("data", {}).get("guid") if isinstance(panel.get("data"), dict) else None)
                                    if panel_guid:
                                        created_objects.append(panel_guid)
                                        await call_rhino("/gh/connect", "POST", {
                                            "sourceGuid": panel_guid,
                                            "targetGuid": comp_instance,
                                            "targetParam": param_name
                                        }, port=port)
                                        wired_inputs.append(param_name)
                                        input_values[param_name] = {"type": "boolean", "value": value}

                                elif param_type == "curve":
                                    # Create Circle as curve source
                                    circle = await call_rhino("/gh/create-component", "POST", {
                                        "guid": "807b86e3-be8d-4970-92b5-f8cdcb45b06b",  # Circle (Curve > Primitive)
                                        "x": source_x, "y": source_y
                                    }, port=port)
                                    # Extract guid - may be at top level or in "data"
                                    circle_guid = circle.get("guid") or (circle.get("data", {}).get("guid") if isinstance(circle.get("data"), dict) else None)
                                    debug_info["circle_response"] = str(circle)[:300]
                                    debug_info["circle_guid"] = circle_guid
                                    if circle_guid:
                                        created_objects.append(circle_guid)
                                        circle_connect = await call_rhino("/gh/connect", "POST", {
                                            "sourceGuid": circle_guid,
                                            "sourceParam": "C",
                                            "targetGuid": comp_instance,
                                            "targetParam": param_name
                                        }, port=port)
                                        debug_info["circle_connect_result"] = str(circle_connect)[:300]
                                        wired_inputs.append(param_name)
                                        input_values[param_name] = {"type": "curve", "source": "Circle"}

                                elif param_type == "surface":
                                    # Create Sphere for surface
                                    sphere = await call_rhino("/gh/create-component", "POST", {
                                        "guid": "dabc854d-f50e-408a-b001-d043c7de151d",  # Sphere
                                        "x": source_x, "y": source_y
                                    }, port=port)
                                    # Extract guid - may be at top level or in "data"
                                    sphere_guid = sphere.get("guid") or (sphere.get("data", {}).get("guid") if isinstance(sphere.get("data"), dict) else None)
                                    if sphere_guid:
                                        created_objects.append(sphere_guid)
                                        await call_rhino("/gh/connect", "POST", {
                                            "sourceGuid": sphere_guid,
                                            "sourceParam": "S",
                                            "targetGuid": comp_instance,
                                            "targetParam": param_name
                                        }, port=port)
                                        wired_inputs.append(param_name)
                                        input_values[param_name] = {"type": "surface", "source": "Sphere"}

                        # Solve the definition
                        await call_rhino("/gh/solve", "POST", {}, port=port)
                        await asyncio.sleep(0.2)

                        # Capture errors and outputs
                        errors_result_raw = await call_rhino("/gh/errors", "GET", {}, port=port)
                        # Unwrap the {"success": ..., "data": ...} structure
                        errors_result = errors_result_raw.get("data", errors_result_raw) if isinstance(errors_result_raw.get("data"), dict) else errors_result_raw
                        debug_info["errors_result"] = str(errors_result)[:500]
                        comp_errors = []
                        comp_warnings = []

                        # Response structure: {"errors": [{guid, errors: [], warnings: []}, ...], "warnings": [...]}
                        for err_component in errors_result.get("errors", []):
                            if err_component.get("guid") == comp_instance:
                                # Extract error messages from the component's errors array
                                comp_errors.extend(err_component.get("errors", []))

                        for warn_component in errors_result.get("warnings", []):
                            if warn_component.get("guid") == comp_instance:
                                # Extract warning messages from the component's warnings array
                                comp_warnings.extend(warn_component.get("warnings", []))

                        # Get output data structures
                        comp_details_after_raw = await call_rhino("/gh/component", "GET", {"guid": comp_instance}, port=port)
                        # Unwrap the {"success": ..., "data": ...} structure
                        comp_details_after = comp_details_after_raw.get("data", comp_details_after_raw) if isinstance(comp_details_after_raw.get("data"), dict) else comp_details_after_raw
                        outputs = {}
                        for out_param in comp_details_after.get("params", {}).get("outputs", []):
                            out_name = out_param.get("name", "?")
                            outputs[out_name] = {
                                "type": out_param.get("typeName", "unknown"),
                                "count": out_param.get("dataCount", 0)
                            }

                        # Determine status
                        if comp_errors:
                            status = "error"
                        elif comp_warnings:
                            status = "warning"
                        else:
                            status = "success"

                        # Check for correction (success after previous failure)
                        correction_detected = False
                        suggested_learning = None

                        if previous_obs_id and status == "success":
                            prev_obs = observations_data.get("observations", {}).get(previous_obs_id)
                            if prev_obs and prev_obs.get("result", {}).get("status") in ("error", "warning"):
                                correction_detected = True
                                suggested_learning = {
                                    "component_guid": component_guid,
                                    "observation_ids": [previous_obs_id, obs_id],
                                    "working_config": {
                                        "id": f"{component_name.lower()}_{len(input_values)}",
                                        "description": hypothesis[:50],
                                        "config": input_values
                                    },
                                    "gotcha": f"Corrected from attempt {attempt-1}: {hypothesis}"
                                }

                        # Generate next suggestion if failed
                        next_suggestion = None
                        if status == "error" and comp_errors:
                            error_msg = comp_errors[0].lower()
                            # Parse error for hints
                            if "only" in error_msg and "allowed" in error_msg:
                                next_suggestion = f"Error mentions allowed values. Try extracting valid values from: {comp_errors[0]}"
                            elif "null" in error_msg or "none" in error_msg:
                                next_suggestion = "Input is null/none. Try providing a valid source component."
                            elif "type" in error_msg:
                                next_suggestion = "Type mismatch. Check input type matches parameter expectation."

                        # Create observation record
                        observation = {
                            "id": obs_id,
                            "timestamp": datetime.now().isoformat() + "Z",
                            "session_id": session_id,
                            "component_guid": component_guid,
                            "component_name": component_name,
                            "attempt": attempt,
                            "hypothesis": hypothesis,
                            "intent": intent,
                            "config": input_values,
                            "result": {
                                "status": status,
                                "outputs": outputs,
                                "errors": comp_errors,
                                "warnings": comp_warnings
                            },
                            "learned": "",
                            "previous_attempt_id": previous_obs_id
                        }

                        # Save observation
                        observations_data["observations"][obs_id] = observation
                        observations_data["last_updated"] = datetime.now().isoformat() + "Z"

                        obs_file.parent.mkdir(parents=True, exist_ok=True)
                        with open(obs_file, "w") as f:
                            json.dump(observations_data, f, indent=2)

                        # Cleanup if requested
                        if cleanup and created_objects:
                            for obj_guid in created_objects:
                                try:
                                    await call_rhino("/gh/delete", "POST", {"guids": [obj_guid]}, port=port)
                                except:
                                    pass

                        result = {
                            "success": True,
                            "data": {
                                "observation_id": obs_id,
                                "result": status,
                                "outputs": outputs,
                                "errors": comp_errors,
                                "warnings": comp_warnings,
                                "next_suggestion": next_suggestion,
                                "correction_detected": correction_detected,
                                "suggested_learning": suggested_learning,
                                "_debug": debug_info
                            }
                        }

                except Exception as e:
                    import traceback
                    result = {"success": False, "data": f"Investigation failed: {str(e)}\n{traceback.format_exc()}"}

        case "gh_record_investigation":
            # Record verified learnings to knowledge graph
            from datetime import datetime
            from pathlib import Path

            component_guid = arguments.get("component_guid")
            observation_ids = arguments.get("observation_ids", [])
            working_config = arguments.get("working_config", {})
            gotcha = arguments.get("gotcha", "")
            context = arguments.get("context")

            if not component_guid:
                result = {"success": False, "data": "Missing required parameter: component_guid"}
            elif not observation_ids:
                result = {"success": False, "data": "Missing required parameter: observation_ids"}
            elif not working_config:
                result = {"success": False, "data": "Missing required parameter: working_config"}
            elif not gotcha:
                result = {"success": False, "data": "Missing required parameter: gotcha"}
            else:
                try:
                    tiered_file = resolve_writable_knowledge_path("gh", "tiered_knowledge.json")
                    tiered_read_path = tiered_file if tiered_file.exists() else resolve_readable_knowledge_path("gh", "tiered_knowledge.json")
                    obs_file = resolve_writable_knowledge_path("gh", "gh_observations.json")

                    # Load tiered knowledge
                    if tiered_read_path.exists():
                        with open(tiered_read_path, "r") as f:
                            tiered_data = json.load(f)
                    else:
                        result = {"success": False, "data": "tiered_knowledge.json not found"}
                        # Skip to match case end
                        raise FileNotFoundError("tiered_knowledge.json")

                    if not obs_file.exists():
                        result = {"success": False, "data": "gh_observations.json not found"}
                        raise FileNotFoundError("gh_observations.json")

                    with open(obs_file, "r") as f:
                        observations_data = json.load(f)

                    observations = observations_data.get("observations", {})
                    working_config_id = working_config.get("id")
                    working_config_description = working_config.get("description")
                    working_config_values = working_config.get("config")
                    validation_error = None

                    missing_observations = [
                        obs_id for obs_id in observation_ids
                        if obs_id not in observations
                    ]
                    if missing_observations:
                        validation_error = "Unknown observation_ids: " + ", ".join(missing_observations)

                    mismatched_component = [
                        obs_id
                        for obs_id in observation_ids
                        if observations.get(obs_id, {}).get("component_guid") != component_guid
                    ]
                    if validation_error is None and mismatched_component:
                        validation_error = (
                            "Observation(s) do not match component_guid: "
                            + ", ".join(mismatched_component)
                        )

                    if validation_error is None and (not isinstance(working_config_id, str) or not working_config_id.strip()):
                        validation_error = "working_config.id must be a non-empty string"
                    if validation_error is None and (
                        not isinstance(working_config_description, str) or not working_config_description.strip()
                    ):
                        validation_error = "working_config.description must be a non-empty string"
                    if validation_error is None and not isinstance(working_config_values, dict):
                        validation_error = "working_config.config must be an object"

                    successful_observations = [
                        observations[obs_id]
                        for obs_id in observation_ids
                        if observations.get(obs_id, {}).get("result", {}).get("status") == "success"
                    ]
                    if validation_error is None and not successful_observations:
                        validation_error = "At least one observation_id must reference a successful investigation result"

                    matching_success = any(
                        obs.get("config", {}) == working_config_values
                        for obs in successful_observations
                    )
                    if validation_error is None and not matching_success:
                        validation_error = (
                            "working_config.config must match the config of a successful observation in observation_ids"
                        )

                    if validation_error is not None:
                        result = {"success": False, "data": validation_error}
                    else:
                        # Find or create component entry
                        components = tiered_data.get("components", {})

                        if component_guid not in components:
                            # Get component info
                            lib_result = await call_rhino("/gh/library", "POST", {"search": component_guid}, port=port)
                            component_name = "Unknown"
                            lib_data = lib_result.get("data", lib_result) if isinstance(lib_result, dict) else {}
                            if isinstance(lib_data, dict) and lib_data.get("components"):
                                for comp in lib_data["components"]:
                                    if comp.get("guid") == component_guid:
                                        component_name = comp.get("name", "Unknown")
                                        break

                            components[component_guid] = {
                                "name": component_name,
                                "investigated": True
                            }

                        comp_entry = components[component_guid]

                        # Add investigations list if not present
                        if "investigations" not in comp_entry:
                            comp_entry["investigations"] = []

                        # Add observation IDs
                        for obs_id in observation_ids:
                            if obs_id not in comp_entry["investigations"]:
                                comp_entry["investigations"].append(obs_id)

                        # Add working_configs list if not present
                        if "working_configs" not in comp_entry:
                            comp_entry["working_configs"] = []

                        # Add the working config
                        working_config_entry = {
                            "id": working_config_id,
                            "description": working_config_description,
                            "config": working_config_values,
                            "verified": datetime.now().strftime("%Y-%m-%d"),
                            "observation_ids": observation_ids
                        }
                        comp_entry["working_configs"].append(working_config_entry)

                        # Add gotchas list if not present
                        if "gotchas" not in comp_entry:
                            comp_entry["gotchas"] = []

                        # Add the gotcha
                        gotcha_entry = {
                            "id": f"gotcha_{len(comp_entry['gotchas'])+1}",
                            "text": gotcha,
                            "source": "investigation",
                            "discovered": datetime.now().strftime("%Y-%m-%d"),
                            "observation_ids": observation_ids
                        }
                        comp_entry["gotchas"].append(gotcha_entry)

                        # Update quick reference if present
                        if "quick" in comp_entry and gotcha:
                            # Append gotcha hint to quick reference
                            quick_hint = gotcha.split(".")[0] if "." in gotcha else gotcha[:50]
                            if quick_hint not in comp_entry["quick"]:
                                comp_entry["quick"] += f" | {quick_hint}"

                        # Save updated tiered knowledge
                        tiered_data["components"] = components
                        tiered_data["last_updated"] = datetime.now().isoformat() + "Z"

                        tiered_file.parent.mkdir(parents=True, exist_ok=True)
                        with open(tiered_file, "w") as f:
                            json.dump(tiered_data, f, indent=2)

                        # Update observations with learned field
                        for obs_id in observation_ids:
                            if obs_id in observations:
                                observations[obs_id]["learned"] = gotcha

                        observations_data["observations"] = observations
                        obs_file.parent.mkdir(parents=True, exist_ok=True)
                        with open(obs_file, "w") as f:
                            json.dump(observations_data, f, indent=2)

                        result = {
                            "success": True,
                            "data": {
                                "recorded": True,
                                "knowledge_updated": True,
                                "updates": {
                                    "working_configs_added": 1,
                                    "gotchas_added": 1,
                                    "observations_linked": len(observation_ids)
                                },
                                "component": comp_entry.get("name", component_guid)
                            }
                        }

                except FileNotFoundError:
                    pass  # Result already set
                except Exception as e:
                    import traceback
                    result = {"success": False, "data": f"Recording failed: {str(e)}\n{traceback.format_exc()}"}

        case "gh_consolidate":
            # Run structural consolidation on GH component knowledge using DSPy
            mode = arguments.get("mode", "full")
            orphan_mode = arguments.get("orphan_mode", "legacy-include")

            if not _configure_dspy_if_available():
                result = {
                    "success": False,
                    "data": "DSPy not configured. Set ANTHROPIC_API_KEY in environment or .env file."
                }
            elif mode == "query":
                # Just return current structure
                from rook.learning.gh_consolidator import query_gh_structure
                try:
                    result = {"success": True, "data": query_gh_structure()}
                except Exception as e:
                    import traceback
                    result = {"success": False, "data": f"Query failed: {str(e)}\n{traceback.format_exc()}"}
            elif mode == "full":
                # Run full consolidation
                from rook.learning.gh_consolidator import GHConsolidator
                try:
                    consolidator = GHConsolidator(orphan_mode=orphan_mode)
                    structure = consolidator.consolidate_full()
                    result = {
                        "success": True,
                        "data": {
                            "mode": "full",
                            "consolidated": True,
                            "stats": {
                                "component_count": structure.component_count,
                                "raw_components": consolidator.raw_component_count,
                                "active_components": consolidator.active_component_count,
                                "deprecated_skipped": consolidator.deprecated_skipped_count,
                                "unknown_guids": consolidator.unknown_guid_count,
                                "families": len(structure.families),
                                "shared_behaviors": len(structure.shared_behaviors),
                                "similar_pairs": len(structure.similar_pairs),
                                "io_patterns": len(structure.io_patterns),
                            },
                            "families": list(structure.families.keys()),
                            "output_path": str(consolidator.structure_path),
                            "tiered_knowledge_updated": True,
                        }
                    }
                except Exception as e:
                    import traceback
                    result = {"success": False, "data": f"Consolidation failed: {str(e)}\n{traceback.format_exc()}"}
            elif mode == "incremental":
                # Incremental mode - place new components
                from rook.learning.gh_consolidator import GHConsolidator
                try:
                    consolidator = GHConsolidator(orphan_mode=orphan_mode)
                    structure = consolidator.load_structure()
                    if not structure or structure.consolidation_count == 0:
                        result = {
                            "success": False,
                            "data": "No existing structure. Run full consolidation first."
                        }
                    else:
                        # Load components and find new ones
                        components = consolidator.load_components()
                        existing_guids = set()
                        for family in structure.families.values():
                            existing_guids.update(family.components)

                        new_guids = [g for g in components.keys() if g not in existing_guids]

                        placements = []
                        for guid in new_guids:
                            placement = consolidator.place_new_component(guid, components[guid])
                            placements.append(placement)

                        result = {
                            "success": True,
                            "data": {
                                "mode": "incremental",
                                "new_components": len(new_guids),
                                "placements": placements,
                            }
                        }
                except Exception as e:
                    import traceback
                    result = {"success": False, "data": f"Incremental consolidation failed: {str(e)}\n{traceback.format_exc()}"}
            else:
                result = {"success": False, "data": f"Unknown mode: {mode}. Use 'full', 'incremental', or 'query'."}

        case "gh_structure_query":
            # Query the GH component structure
            from rook.learning.gh_consolidator import query_gh_structure

            guid = arguments.get("guid")
            family = arguments.get("family")
            name = arguments.get("name")
            stable_key = arguments.get("stable_key")

            try:
                result_data = query_gh_structure(guid=guid, family=family, name=name, stable_key=stable_key)
                result = {"success": True, "data": result_data}
            except Exception as e:
                import traceback
                result = {"success": False, "data": f"Structure query failed: {str(e)}\n{traceback.format_exc()}"}

        case "gh_batch_component_info":
            try:
                selector_kind, selectors, body = (
                    _validate_gh_batch_component_info_arguments(arguments)
                )
            except ValueError as exc:
                result = {
                    "success": False,
                    "data": {
                        "error": "invalid_arguments",
                        "name": name,
                        "fields": [str(exc)],
                    },
                }
            else:
                host_result = await call_rhino(
                    "/gh/batch-component-info", "POST", body, port=port
                )
                result = _project_gh_batch_component_info_result(
                    selector_kind, selectors, host_result
                )

        case "gh_execute_intent":
            # Import the knowledge and execution components
            from rook.learning.gh_knowledge import get_gh_knowledge_store

            # Check DSPy availability
            DSPY_AVAILABLE = False
            try:
                from rook.learning.dspy_modules import GHIntentResolver, GHWiringExecutor
                from rook.learning.dspy_config import configure_dspy, is_configured
                if not is_configured():
                    configure_dspy()
                DSPY_AVAILABLE = True
            except Exception as dspy_err:
                logger.info(f"DSPy not available for GH intent resolution: {dspy_err}")

            intent = arguments.get("intent", "")
            base_x = arguments.get("x", 100)
            base_y = arguments.get("y", 100)
            plan_dict = arguments.get("plan", None)

            # Phase 4: Validate plan if provided
            validated_plan = None
            plan_validation_failed = False
            if plan_dict is not None:
                from rook.learning.plan_validator import validate_plan
                is_valid, plan_errors, validated_plan = validate_plan(plan_dict)
                if not is_valid:
                    result = {
                        "success": False,
                        "data": "Plan validation failed",
                        "errors": plan_errors,
                        "hint": "Required plan fields: reasoning, sub_problems, sequence, success_criteria"
                    }
                    plan_validation_failed = True
                else:
                    logger.info(f"Validated plan for intent '{intent}': {validated_plan.summary()}")

            if plan_validation_failed:
                pass  # result already set above
            elif not intent:
                result = {"success": False, "data": "Missing required parameter: intent"}
            else:
                try:
                    # Step 0: Query unified knowledge store for struggles and recipes
                    patterns_applied = []
                    pattern_gotchas = []
                    pattern_preconditions = []
                    pattern_verification_info = []
                    unified_recipes = []  # Recipes from unified store

                    try:
                        # Query unified store for struggles (problem→solution patterns)
                        unified_store = get_unified_store()
                        unified_struggles = unified_store.search(
                            intent=intent,
                            note_type="struggle",
                            tier="context",
                            limit=3
                        )
                        for s in unified_struggles:
                            patterns_applied.append(s.get("note_id", ""))
                            pattern_verification_info.append({
                                "pattern_id": s.get("note_id"),
                                "name": s.get("name"),
                                "source": "unified_store",
                            })
                            # Collect gotchas from anti-patterns
                            for anti in s.get("anti_patterns", []):
                                if isinstance(anti, dict):
                                    mistake = anti.get("mistake", "")
                                    symptom = anti.get("symptom", "")
                                    if mistake:
                                        gotcha = mistake
                                        if symptom:
                                            gotcha += f" (symptom: {symptom})"
                                        pattern_gotchas.append(gotcha)
                            # Collect preconditions
                            pattern_preconditions.extend(s.get("preconditions", []))

                        # Also query for matching recipes (workflow patterns)
                        unified_recipes = unified_store.search(
                            intent=intent,
                            note_type="recipe",
                            tier="context",
                            limit=3
                        )
                        for recipe in unified_recipes:
                            patterns_applied.append(recipe.get("note_id", ""))
                            pattern_verification_info.append({
                                "pattern_id": recipe.get("note_id"),
                                "name": recipe.get("name"),
                                "source": "unified_store",
                                "type": "recipe",
                                "components": recipe.get("components", [])[:5],  # First 5 components
                            })

                        # Query for teaching notes (tutorial content)
                        unified_teaching = unified_store.search(
                            intent=intent,
                            note_type="teaching",
                            tier="context",
                            limit=2
                        )
                        for teaching in unified_teaching:
                            pattern_verification_info.append({
                                "pattern_id": teaching.get("note_id"),
                                "name": teaching.get("name"),
                                "source": "unified_store",
                                "type": "teaching",
                                "solution_principle": teaching.get("solution_principle", "")[:300],
                            })

                        if unified_struggles or unified_recipes or unified_teaching:
                            logger.info(f"Unified store: {len(unified_struggles)} struggles, {len(unified_recipes)} recipes, {len(unified_teaching)} teaching for '{intent}'")
                    except Exception as unified_err:
                        logger.debug(f"Unified store query skipped: {unified_err}")

                    # Also query legacy PatternStore for backward compatibility
                    try:
                        from rook.learning.pattern_store import PatternStore
                        pattern_store = PatternStore(auto_save=False, enable_evolution=False, verify_on_search=True)
                        matching_patterns = pattern_store.search(intent=intent, limit=3, verify=True)
                        for p in matching_patterns:
                            if p.pattern_id not in patterns_applied:
                                patterns_applied.append(p.pattern_id)
                                pattern_verification_info.append({
                                    "pattern_id": p.pattern_id,
                                    "name": p.name,
                                    "verification": p.verification_to_dict(),
                                })
                                for anti in p.anti_patterns:
                                    if isinstance(anti, dict):
                                        mistake = anti.get("mistake", "")
                                        symptom = anti.get("symptom", "")
                                        if mistake:
                                            gotcha = mistake
                                            if symptom:
                                                gotcha += f" (symptom: {symptom})"
                                            pattern_gotchas.append(gotcha)
                                pattern_preconditions.extend(p.preconditions)
                        if matching_patterns:
                            verified_count = sum(1 for p in matching_patterns if p.verification_status == "verified")
                            logger.info(f"PatternStore: {len(matching_patterns)} patterns for '{intent}' ({verified_count} verified)")
                    except Exception as pattern_err:
                        logger.debug(f"Pattern memory query skipped: {pattern_err}")

                    # Step 1: Query knowledge for component candidates
                    store = get_gh_knowledge_store()
                    knowledge = store.query(intent, "context")

                    if not knowledge.get("guids"):
                        result = {
                            "success": False,
                            "data": f"No components found for intent: {intent}",
                            "hint": "Try more specific terms like 'sphere', 'slider', 'addition'",
                            # Include unified knowledge even when no components found
                            "patterns_applied": patterns_applied if patterns_applied else None,
                            "pattern_verification": pattern_verification_info if pattern_verification_info else None,
                            "unified_recipes": unified_recipes if unified_recipes else None,
                        }
                    else:
                        components = knowledge.get("components", [])
                        created = []
                        errors = []
                        batch_partial_success = False
                        batch_verification_note = None
                        spacing = 200
                        wiring_plan = None
                        values_to_set = None
                        dspy_confidence = None
                        dspy_rationale = None
                        low_confidence_rejected = False

                        # Step 2: DSPy Intent Resolution (if available)
                        if DSPY_AVAILABLE:
                            try:
                                resolver = GHIntentResolver()

                                # Get canvas state only when intent implies existing-canvas context.
                                # Default-open: uncertain intents still fetch. Only clearly pure-creation
                                # intents skip the round-trip. This saves ~30-80ms per call and improves
                                # DSPy cache hit rate by removing canvas_state from the prompt.
                                _CANVAS_CONTEXT_KEYWORDS = (
                                    "attach", "connect to", "wire to", "link to",
                                    "use selected", "from selected", "selected object",
                                    "modify", "change", "update", "edit",
                                    "add to existing", "existing",
                                    "move", "rearrange", "rewire",
                                )
                                intent_lower = intent.lower()
                                needs_canvas = any(kw in intent_lower for kw in _CANVAS_CONTEXT_KEYWORDS)
                                if needs_canvas:
                                    canvas_result = await call_rhino("/gh/query", "GET", {}, port=port)
                                    canvas_state = (
                                        canvas_objects_from_payload(canvas_result.get("data", {}))
                                        if canvas_result.get("success")
                                        else []
                                    )
                                else:
                                    canvas_state = []

                                # Build tiered knowledge dict
                                tiered_knowledge = []
                                for c in components:
                                    tiered_knowledge.append({
                                        "guid": c.get("guid"),
                                        "name": c.get("name"),
                                        "family": c.get("family"),
                                        "quick": c.get("quick", ""),
                                        "params": c.get("params", {}),
                                        "deprecated": c.get("deprecated", False),
                                    })

                                # Call DSPy resolver
                                resolution = resolver.forward(
                                    user_intent=intent,
                                    candidate_guids=knowledge.get("guids", []),
                                    tiered_knowledge=tiered_knowledge,
                                    canvas_state=canvas_state,
                                )

                                # Extract DSPy results
                                components_to_create = resolution.components_to_create
                                wiring_plan = resolution.wiring_plan
                                values_to_set = resolution.values_to_set
                                dspy_confidence = resolution.confidence
                                dspy_rationale = resolution.rationale

                                logger.info(f"DSPy resolved intent with confidence {dspy_confidence}: {dspy_rationale}")

                                # Reject low-confidence resolutions to avoid creating wrong components
                                MIN_CONFIDENCE = 0.3
                                if dspy_confidence is not None and float(dspy_confidence) < MIN_CONFIDENCE:
                                    logger.warning(f"DSPy confidence {dspy_confidence} below threshold {MIN_CONFIDENCE}, rejecting resolution")
                                    low_confidence_rejected = True

                                # Build all_positioned from DSPy plan
                                all_positioned = []
                                if not low_confidence_rejected:
                                    # Clamp DSPy offsets to reasonable range to prevent
                                    # components scattering across the canvas
                                    MAX_OFFSET = 2000
                                    for comp_plan in components_to_create:
                                        guid = comp_plan.get("guid")
                                        # Find matching component info
                                        comp_info = next((c for c in components if c.get("guid") == guid), None)
                                        if comp_info:
                                            dx = comp_plan.get("x", 0)
                                            dy = comp_plan.get("y", 0)
                                            # Clamp offsets so components stay near base position
                                            dx = max(-MAX_OFFSET, min(MAX_OFFSET, dx))
                                            dy = max(-MAX_OFFSET, min(MAX_OFFSET, dy))
                                            x = base_x + dx
                                            y = base_y + dy
                                            all_positioned.append((comp_info, x, y))

                            except Exception as dspy_err:
                                logger.warning(f"DSPy resolution failed, using fallback: {dspy_err}")
                                DSPY_AVAILABLE = False  # Fall through to legacy logic

                        # Fallback: Hardcoded categorization (if DSPy unavailable or failed)
                        # Skip fallback if we explicitly rejected due to low confidence
                        if low_confidence_rejected:
                            result = {
                                "success": False,
                                "data": f"Intent '{intent}' could not be confidently resolved (confidence: {dspy_confidence})",
                                "dspy_confidence": dspy_confidence,
                                "dspy_rationale": dspy_rationale,
                                "hint": "Try more specific terms, or use gh_explore_component with a known GUID to place the component directly.",
                                "patterns_applied": patterns_applied if patterns_applied else None,
                            }
                        elif not DSPY_AVAILABLE or not all_positioned:
                            # GH data flows left-to-right: inputs (sliders/params) → main components
                            inputs = []  # Sliders, panels, params - go on LEFT
                            mains = []   # Main components (Sphere, Addition, etc.) - go on RIGHT

                            for comp in components:
                                family = comp.get("family", "").lower()
                                name = comp.get("name", "").lower()
                                if family == "params" or any(t in name for t in ["slider", "panel", "number", "integer", "point"]):
                                    inputs.append(comp)
                                else:
                                    mains.append(comp)

                            all_positioned = []
                            for i, comp in enumerate(inputs):
                                x = base_x - ((len(inputs) - i) * spacing)
                                all_positioned.append((comp, x, base_y))
                            for i, comp in enumerate(mains):
                                x = base_x + (i * spacing)
                                all_positioned.append((comp, x, base_y))

                        # PR-3: Script-component handoff check. Refuses to
                        # create modern RhinoCode Python 3 / C# Script
                        # components via /gh/create-component and points the
                        # caller at gh_create_script. Must run post-resolution
                        # (both DSPy and fallback) and pre-dispatch. See
                        # rook_docs/2026-04-21-gh-script-component-routing-
                        # design-pass.md §PR-3.
                        _handoff_response = _check_script_component_handoff(
                            [comp for comp, _, _ in all_positioned],
                            arguments,
                        )
                        if _handoff_response is not None:
                            raise _GhScriptHandoffRequired(_handoff_response)

                        # ─── Batch execution via gh_edit ───────────────────────
                        # Assemble a single gh_edit document (create + connect +
                        # set_values) instead of N sequential HTTP calls. This
                        # collapses per-component/per-wire round-trip overhead
                        # into one atomic call.

                        # Helper: build nickName→input-index map from knowledge-store params
                        def _nick_to_input_idx(comp_info: dict) -> dict[str, int]:
                            """Map param nickNames to input indices for flow strings.

                            Knowledge-store params are {nickName: type} dicts whose key
                            order matches the GH param order (verified against live Sphere,
                            Extrude, Circle, Mesh Sphere components).
                            """
                            params = comp_info.get("params", {})
                            inputs = params.get("inputs", {})
                            if isinstance(inputs, dict):
                                return {nick: i for i, nick in enumerate(inputs.keys())}
                            return {}

                        # Step A: Get epoch for gh_edit
                        snapshot_result = await call_rhino("/gh/snapshot", "POST", {"include_data": False}, port=port)
                        edit_epoch = None
                        if snapshot_result.get("success"):
                            edit_epoch = snapshot_result.get("data", {}).get("epoch")

                        batch_ok = edit_epoch is not None

                        if batch_ok:
                            # Step B: Build create array
                            edit_create = []
                            # Track temp_id → (comp_info, name) for wiring and response
                            temp_id_map: list[tuple[dict, str, int, int]] = []  # [(comp_info, name, x, y), ...]

                            for i, (comp, x, y) in enumerate(all_positioned):
                                guid = comp.get("guid", "")
                                name = comp.get("name", "Unknown")
                                family = comp.get("family", "").lower()
                                temp_id = f"T{i + 1}"

                                # Detect sliders, panels, toggles for special create types
                                name_lower = name.lower()
                                if "slider" in name_lower and "number" in name_lower:
                                    entry = {
                                        "temp_id": temp_id,
                                        "type": "slider",
                                        "nick": comp.get("nickname", ""),
                                        "pos": [x, y],
                                    }
                                elif "panel" in name_lower and family == "params":
                                    entry = {
                                        "temp_id": temp_id,
                                        "type": "panel",
                                        "content": "",
                                        "pos": [x, y],
                                    }
                                elif "toggle" in name_lower or "boolean" in name_lower:
                                    entry = {
                                        "temp_id": temp_id,
                                        "type": "toggle",
                                        "value": True,
                                        "pos": [x, y],
                                    }
                                else:
                                    entry = {
                                        "temp_id": temp_id,
                                        "guid": guid,
                                        "pos": [x, y],
                                    }

                                edit_create.append(entry)
                                temp_id_map.append((comp, name, x, y))

                            # Step C: Build connect array from DSPy wiring_plan
                            edit_connect = []
                            wiring_results = []

                            if wiring_plan:
                                for wire_spec in wiring_plan:
                                    try:
                                        src_idx = wire_spec.get("source_index", 0)
                                        tgt_idx = wire_spec.get("target_index", 1)
                                        tgt_param = wire_spec.get("target_param", "")

                                        if src_idx < len(temp_id_map) and tgt_idx < len(temp_id_map):
                                            src_tid = f"T{src_idx + 1}"
                                            tgt_tid = f"T{tgt_idx + 1}"
                                            src_comp = temp_id_map[src_idx][0]
                                            tgt_comp = temp_id_map[tgt_idx][0]

                                            # Source is always output 0 (sliders, panels, single-output components)
                                            src_out_idx = 0

                                            # Resolve target param nickName → input index
                                            nick_map = _nick_to_input_idx(tgt_comp)
                                            tgt_in_idx = nick_map.get(tgt_param)
                                            if tgt_in_idx is None:
                                                # Try case-insensitive match
                                                tgt_param_lower = tgt_param.lower()
                                                for nick, idx in nick_map.items():
                                                    if nick.lower() == tgt_param_lower:
                                                        tgt_in_idx = idx
                                                        break
                                            if tgt_in_idx is None:
                                                # Last resort: param index 0
                                                logger.warning(f"Could not resolve param '{tgt_param}' on {tgt_comp.get('name')}, defaulting to I0")
                                                tgt_in_idx = 0

                                            flow = f"{src_tid}.O{src_out_idx}>{tgt_tid}.I{tgt_in_idx}"
                                            edit_connect.append(flow)
                                            wiring_results.append({
                                                "source": temp_id_map[src_idx][1],
                                                "target": temp_id_map[tgt_idx][1],
                                                "param": tgt_param,
                                            })
                                    except Exception as wire_err:
                                        logger.warning(f"Batch wiring plan entry failed: {wire_err}")

                            elif len(temp_id_map) > 1:
                                # Fallback: auto-wirer for connect flow strings
                                try:
                                    from rook.learning.gh_auto_wirer import GHAutoWirer
                                    auto_wirer = GHAutoWirer()

                                    # Build fake "created" list and component_params for the auto-wirer
                                    fake_created = []
                                    fake_params = {}
                                    for i, (comp, name, x, y) in enumerate(temp_id_map):
                                        fake_guid = f"T{i + 1}"  # Use temp_id as stand-in
                                        fake_created.append({
                                            "name": name,
                                            "instance_guid": fake_guid,
                                            "component_guid": comp.get("guid", ""),
                                        })
                                        # Build params from knowledge store
                                        ks_params = comp.get("params", {})
                                        if ks_params and isinstance(ks_params.get("inputs"), dict):
                                            converted = [
                                                {"name": n, "nickName": n, "type": t}
                                                for n, t in ks_params["inputs"].items()
                                            ]
                                            fake_params[fake_guid] = {"inputs": converted, "outputs": []}
                                        # else: auto-wirer will skip this component (no params)

                                    fallback_plan = auto_wirer.generate_wiring_plan(fake_created, fake_params)
                                    for wire_spec in fallback_plan:
                                        src_tid = wire_spec["source_guid"]  # Already a T-id
                                        tgt_tid = wire_spec["target_guid"]
                                        tgt_nick = wire_spec["target_param"]

                                        # Find target component index to resolve nick→input index
                                        tgt_i = int(tgt_tid[1:]) - 1
                                        tgt_comp = temp_id_map[tgt_i][0]
                                        nick_map = _nick_to_input_idx(tgt_comp)
                                        tgt_in_idx = nick_map.get(tgt_nick, 0)

                                        flow = f"{src_tid}.O0>{tgt_tid}.I{tgt_in_idx}"
                                        edit_connect.append(flow)
                                        wiring_results.append({
                                            "source": temp_id_map[int(src_tid[1:]) - 1][1],
                                            "target": temp_id_map[tgt_i][1],
                                            "param": tgt_nick,
                                        })
                                    if fallback_plan:
                                        logger.info(f"Auto-wirer generated {len(fallback_plan)} flow strings for batch")
                                except Exception as autowire_err:
                                    logger.warning(f"Batch auto-wiring failed: {autowire_err}")

                            # Step D: Build set_values from DSPy values_to_set
                            edit_set_values = []
                            values_applied = []
                            if values_to_set:
                                for val_spec in values_to_set:
                                    idx = val_spec.get("component_index", -1)
                                    value = val_spec.get("value")
                                    if 0 <= idx < len(temp_id_map) and value is not None:
                                        tid = f"T{idx + 1}"
                                        edit_set_values.append({"id": tid, "value": value})
                                        values_applied.append({
                                            "guid": tid,
                                            "value": value,
                                        })

                            # Step E: Submit single gh_edit call
                            edit_doc: dict = {"epoch": edit_epoch}
                            if edit_create:
                                edit_doc["create"] = edit_create
                            if edit_connect:
                                edit_doc["connect"] = edit_connect
                            if edit_set_values:
                                edit_doc["set_values"] = edit_set_values

                            edit_result = await call_rhino("/gh/edit", "POST", edit_doc, port=port)

                            edit_result, should_fallback, batch_created, edit_errors = _prepare_batch_gh_edit_result(
                                edit_result,
                                temp_id_map,
                            )

                            if not should_fallback:
                                created.extend(batch_created)
                                if edit_errors:
                                    errors.extend(edit_errors)

                                edit_data = edit_result.get("data", {})
                                batch_partial_success = edit_result.get("partial_success") is True or (
                                    isinstance(edit_data, dict) and edit_data.get("partial_success") is True
                                )
                                if batch_partial_success:
                                    batch_verification_note = (
                                        edit_result.get("verification_note")
                                        or (edit_data.get("verification_note") if isinstance(edit_data, dict) else None)
                                    )
                                edit_summary = edit_data.get("edit_summary", {}) if isinstance(edit_data, dict) else {}
                                created_count = edit_summary.get("created", 0) if isinstance(edit_summary, dict) else len(temp_id_map)
                                wire_count = edit_summary.get("connected", 0) if isinstance(edit_summary, dict) else len(edit_connect)
                                logger.info(f"Batch gh_edit: created {created_count}, connected {wire_count}")
                            else:
                                batch_ok = False
                                logger.warning(f"Batch gh_edit failed: {edit_result.get('data')}, falling back to sequential")

                        # Fallback: sequential creation if batch failed (epoch mismatch, etc.)
                        # This must replicate the full pre-batch behavior: create, wire
                        # (DSPy plan or auto-wirer), set values, so no functionality is
                        # lost when gh_edit fails.
                        if not batch_ok:
                            wiring_results = []
                            values_applied = []
                            for comp, x, y in all_positioned:
                                guid = comp.get("guid")
                                name = comp.get("name", "Unknown")
                                create_result = await call_rhino(
                                    "/gh/create-component", "POST",
                                    {"guid": guid, "name": name, "x": x, "y": y},
                                    port=port
                                )
                                if create_result.get("success"):
                                    instance_guid = create_result.get("data", {}).get("guid")
                                    created.append({
                                        "name": name,
                                        "component_guid": guid,
                                        "instance_guid": instance_guid,
                                        "x": x, "y": y,
                                    })
                                else:
                                    errors.append(f"Failed to create {name}: {create_result.get('data')}")

                            # Sequential wiring: DSPy plan first
                            if wiring_plan and len(created) > 0:
                                for wire_spec in wiring_plan:
                                    try:
                                        source_idx = wire_spec.get("source_index", 0)
                                        target_idx = wire_spec.get("target_index", 1)
                                        target_param = wire_spec.get("target_param", "")
                                        if source_idx < len(created) and target_idx < len(created):
                                            wire_result = await call_rhino(
                                                "/gh/connect", "POST",
                                                {
                                                    "sourceGuid": created[source_idx].get("instance_guid"),
                                                    "targetGuid": created[target_idx].get("instance_guid"),
                                                    "targetParam": target_param,
                                                },
                                                port=port
                                            )
                                            if wire_result.get("success"):
                                                wiring_results.append({
                                                    "source": created[source_idx].get("name"),
                                                    "target": created[target_idx].get("name"),
                                                    "param": target_param,
                                                })
                                    except Exception as wire_err:
                                        logger.warning(f"Sequential wiring failed: {wire_err}")

                            # Sequential wiring: auto-wirer fallback if DSPy didn't wire
                            if not wiring_results and len(created) > 1:
                                try:
                                    from rook.learning.gh_auto_wirer import GHAutoWirer
                                    auto_wirer = GHAutoWirer()
                                    component_params = {}
                                    for comp_entry in created:
                                        comp_guid = comp_entry.get("instance_guid")
                                        if not comp_guid:
                                            continue
                                        creation_guid = comp_entry.get("component_guid", "")
                                        ks_params = None
                                        for candidate in components:
                                            if candidate.get("guid") == creation_guid:
                                                ks_params = candidate.get("params", {})
                                                break
                                        if ks_params and isinstance(ks_params.get("inputs"), dict):
                                            converted_inputs = [
                                                {"name": n, "nickName": n, "type": t}
                                                for n, t in ks_params["inputs"].items()
                                            ]
                                            converted_outputs = []
                                            if isinstance(ks_params.get("outputs"), dict):
                                                converted_outputs = [
                                                    {"name": n, "nickName": n, "type": t}
                                                    for n, t in ks_params["outputs"].items()
                                                ]
                                            component_params[comp_guid] = {
                                                "inputs": converted_inputs,
                                                "outputs": converted_outputs,
                                            }
                                        else:
                                            comp_info = await call_rhino(
                                                "/gh/component", "GET",
                                                {"guid": comp_guid}, port=port
                                            )
                                            if comp_info.get("success"):
                                                component_params[comp_guid] = comp_info.get("data", {}).get("params", {})
                                    fallback_plan = auto_wirer.generate_wiring_plan(created, component_params)
                                    for wire_spec in fallback_plan:
                                        wire_result = await call_rhino(
                                            "/gh/connect", "POST",
                                            {
                                                "sourceGuid": wire_spec["source_guid"],
                                                "targetGuid": wire_spec["target_guid"],
                                                "targetParam": wire_spec["target_param"],
                                            },
                                            port=port
                                        )
                                        if wire_result.get("success"):
                                            source_name = next(
                                                (c["name"] for c in created if c.get("instance_guid") == wire_spec["source_guid"]),
                                                "Unknown"
                                            )
                                            target_name = next(
                                                (c["name"] for c in created if c.get("instance_guid") == wire_spec["target_guid"]),
                                                "Unknown"
                                            )
                                            wiring_results.append({
                                                "source": source_name,
                                                "target": target_name,
                                                "param": wire_spec["target_param"],
                                            })
                                    if fallback_plan:
                                        logger.info(f"Sequential auto-wirer connected {len(wiring_results)} wires")
                                except Exception as autowire_err:
                                    logger.warning(f"Sequential auto-wiring failed: {autowire_err}")

                            # Sequential values_to_set
                            if values_to_set and len(created) > 0:
                                try:
                                    from rook.learning.gh_auto_wirer import GHAutoWirer
                                    auto_wirer = GHAutoWirer()
                                    value_calls = auto_wirer.build_value_calls(created, values_to_set)
                                    for val_call in value_calls:
                                        set_result = await call_rhino(
                                            "/gh/set-value", "POST",
                                            {"guid": val_call["guid"], "value": val_call["value"]},
                                            port=port
                                        )
                                        if set_result.get("success"):
                                            values_applied.append(val_call)
                                    if values_applied:
                                        logger.info(f"Sequential: applied {len(values_applied)} initial values")
                                except Exception as val_err:
                                    logger.warning(f"Sequential value-setting failed: {val_err}")

                        # Step 3: Trigger solution
                        if created:
                            await call_rhino("/gh/solve", "POST", {"delay": 100}, port=port)

                        # Build response with DSPy info if available
                        # Merge gotchas from component knowledge and pattern memory (deduplicated)
                        all_gotchas = list(dict.fromkeys(knowledge.get("gotchas", []) + pattern_gotchas))
                        response_data = {
                            "intent": intent,
                            "components_created": created,
                            "wiring_performed": wiring_results if wiring_results else None,
                            "values_applied": values_applied if values_applied else None,
                            "errors": errors if errors else None,
                            "gotchas": all_gotchas if all_gotchas else None,
                            "knowledge_used": True,
                            "hint": "Components created and wired using type-based auto-wiring. Use gh_errors to check for issues." if wiring_results else "Components created. Auto-wiring matched what it could; manual wiring may be needed for complex setups.",
                        }
                        if batch_partial_success:
                            response_data["partial_success"] = True
                            response_data["verified"] = False
                            if batch_verification_note:
                                response_data["verification_note"] = batch_verification_note

                        # Add pattern info if patterns were matched (Phase 2 + Phase 3)
                        if patterns_applied:
                            response_data["patterns_applied"] = patterns_applied
                            if pattern_preconditions:
                                # Deduplicate preconditions while preserving order
                                unique_preconditions = list(dict.fromkeys(pattern_preconditions))
                                response_data["preconditions"] = unique_preconditions
                            # Include verification status (Phase 3)
                            if pattern_verification_info:
                                response_data["pattern_verification"] = pattern_verification_info

                        # Add DSPy info if available
                        if dspy_confidence is not None:
                            response_data["dspy_confidence"] = dspy_confidence
                            response_data["dspy_rationale"] = dspy_rationale
                            response_data["resolution_method"] = "dspy"
                        else:
                            response_data["resolution_method"] = "fallback"

                        # Phase 4: Add plan info if provided
                        if validated_plan is not None:
                            response_data["plan_executed"] = True
                            response_data["plan_summary"] = validated_plan.summary()
                            # Include unknowns in response for transparency
                            if validated_plan.unknowns:
                                response_data["plan_unknowns"] = validated_plan.unknowns

                            # Phase 4 Enhancement: Step tracking for reflection
                            # Track which plan steps were executed and their status
                            overall_success = len(created) > 0 and len(errors) == 0
                            step_tracking = []
                            for i, step in enumerate(validated_plan.sequence):
                                step_tracking.append({
                                    "step_number": i + 1,
                                    "step": step,
                                    "status": "completed" if overall_success else "failed",
                                    # Link to components created in this execution
                                    "components_created": len(created) if i == len(validated_plan.sequence) - 1 else 0,
                                })
                            response_data["step_tracking"] = step_tracking
                            response_data["steps_completed"] = len(step_tracking) if overall_success else 0
                            response_data["steps_total"] = len(step_tracking)

                        # Phase 6: Add geometric constraint warnings
                        try:
                            from rook.learning.constraints import get_constraint_checker
                            constraint_checker = get_constraint_checker()
                            # Extract component names from all_positioned
                            component_names = [comp.get("name", "") for comp, x, y in all_positioned]
                            constraint_warnings = constraint_checker.get_warnings_for_components(component_names)
                            if constraint_warnings:
                                response_data["constraint_warnings"] = [w.to_dict() for w in constraint_warnings]
                        except Exception as constraint_error:
                            logger.warning(f"Failed to check constraints: {constraint_error}")

                        if low_confidence_rejected:
                            # Override with clear rejection message (result was set in the confidence check)
                            _track_intent_failure(intent, components, f"Low confidence: {dspy_confidence}")
                        else:
                            intent_success = len(created) > 0 and not batch_partial_success
                            result = {
                                "success": intent_success,
                                "data": response_data
                            }
                            # Correction detection for gh_execute_intent
                            if not intent_success:
                                _track_intent_failure(intent, components, "; ".join(errors) if errors else "No components created")
                            else:
                                correction = _check_intent_correction(intent, True, len(created))
                                if correction:
                                    response_data["correction_detected"] = True
                                    response_data["correction_info"] = correction
                                    logger.info(f"Correction detected for intent '{intent}': previously failed with '{correction['error']}'")

                        # Stash metrics extra for _record_observation()
                        result["_metrics_extra"] = {
                            "intent": intent,
                            "dspy_confidence": float(dspy_confidence) if dspy_confidence is not None else 0.0,
                            "components_created": len(created),
                        }

                        # Step 4: Record observation for learning
                        try:
                            from rook.learning.gh_knowledge import get_observation_recorder
                            recorder = get_observation_recorder()

                            # Record what was attempted and outcome
                            success = len(created) > 0 and len(errors) == 0
                            wiring_count = len(wiring_results) if wiring_results else 0
                            recorder.record(
                                component="gh_execute_intent",
                                observation=f"Intent '{intent}': created {len(created)} components, wired {wiring_count}" + (f" (DSPy confidence: {dspy_confidence:.2f})" if dspy_confidence else " (fallback)") + (f", used {len(patterns_applied)} patterns" if patterns_applied else ""),
                                impact="info" if success else "medium",
                                context={
                                    "type": "execute_intent",
                                    "intent": intent,
                                    "components_requested": [c.get("name") for c in components],
                                    "components_created": [c.get("name") for c in created],
                                    "wiring_attempted": wiring_count,
                                    "wiring_details": wiring_results,
                                    "wiring_plan": wiring_plan,
                                    "dspy_confidence": dspy_confidence,
                                    "dspy_rationale": dspy_rationale,
                                    "patterns_applied": patterns_applied if patterns_applied else None,
                                    "errors": errors,
                                    "success": success
                                },
                                tags=["execute_intent", "auto-wiring"] if wiring_count > 0 else ["execute_intent"]
                            )
                        except Exception as obs_error:
                            # Don't fail the main operation if recording fails
                            logger.warning(f"Failed to record observation: {obs_error}")

                        # Step 5: Record to session history for Path 2 meta-learning
                        try:
                            # Phase 4: Include plan in params for session recording
                            session_params = {"intent": intent}
                            if validated_plan is not None:
                                session_params["plan"] = validated_plan.to_dict()

                            entry_id = await _record_gh_to_session(
                                action="gh_execute_intent",
                                params=session_params,
                                result=result,
                                port=port,
                                components_created=[c.get("instance_guid") for c in created if c.get("instance_guid")],
                                connections_made=[
                                    (w.get("source", ""), "output", w.get("target", ""), w.get("param", ""))
                                    for w in (wiring_results or [])
                                ] if wiring_results else None,
                                patterns_applied=patterns_applied if patterns_applied else None,
                            )
                            if entry_id:
                                result["data"]["_entry_id"] = entry_id
                        except Exception as session_error:
                            logger.warning(f"Failed to record to session: {session_error}")

                except _GhScriptHandoffRequired as handoff:
                    # PR-3: Intent would have instantiated a RhinoCode script
                    # component via /gh/create-component, which skips the
                    # transactional pipeline gh_create_script provides.
                    # Return the structured handoff response verbatim; do
                    # not track as a failure (it's a routing correction, not
                    # an execution error) and do not run observation/session
                    # recording (no component was created).
                    result = handoff.response
                except Exception as e:
                    # Don't overwrite low-confidence rejection messages
                    if not low_confidence_rejected:
                        import traceback
                        _track_intent_failure(intent, components if components else [], str(e))
                        result = {
                            "success": False,
                            "data": f"Intent execution failed: {str(e)}",
                            "traceback": traceback.format_exc()
                        }

        # GH Exploration handlers
        case "gh_start_exploration":
            from rook.learning.gh_knowledge import get_observation_recorder
            session_name = arguments.get("session_name", "exploration")
            try:
                recorder = get_observation_recorder()
                session_id = recorder.start_session(session_name)
                result = {
                    "success": True,
                    "data": {
                        "session_id": session_id,
                        "message": f"Started exploration session: {session_id}. All observations will be recorded."
                    }
                }
            except Exception as e:
                result = {"success": False, "data": f"Failed to start session: {str(e)}"}

        case "gh_end_exploration":
            from rook.learning.gh_knowledge import get_observation_recorder
            try:
                recorder = get_observation_recorder()
                summary = recorder.end_session()
                result = {"success": True, "data": summary}
            except Exception as e:
                result = {"success": False, "data": f"Failed to end session: {str(e)}"}

        case "gh_explore_workflow":
            from rook.learning.gh_knowledge import get_observation_recorder, get_gh_knowledge_store

            workflow = arguments.get("workflow", {})
            description = arguments.get("description", "")
            base_x = arguments.get("x", 100)
            base_y = arguments.get("y", 100)

            if not workflow or not description:
                result = {"success": False, "data": "Missing required parameters: workflow and description"}
            else:
                recorder = get_observation_recorder()
                store = get_gh_knowledge_store()
                steps = []
                created_instances = []  # Track (index, instance_guid) for wiring
                spacing = 200

                try:
                    components = workflow.get("components", [])
                    wiring = workflow.get("wiring", [])

                    # Step 1: Create components
                    for i, comp_def in enumerate(components):
                        role = comp_def.get("role", "main")
                        comp_type = comp_def.get("type", "")
                        nickname = comp_def.get("nickname", "")
                        value = comp_def.get("value")

                        # Calculate position based on role
                        if role == "input":
                            x = base_x - ((len([c for c in components if c.get("role") == "input"]) - i) * spacing)
                        else:
                            x = base_x + (i * spacing)
                        y = base_y

                        step_result = {"index": i, "type": comp_type, "role": role}

                        # Handle different component types
                        if comp_type == "slider":
                            create_resp = await call_rhino("/gh/create-slider", "POST", {
                                "nickname": nickname or "Slider",
                                "value": value if value is not None else 50,
                                "x": x, "y": y
                            }, port=port)
                        elif comp_type == "panel":
                            create_resp = await call_rhino("/gh/create-panel", "POST", {
                                "text": str(value) if value is not None else "",
                                "x": x, "y": y
                            }, port=port)
                        else:
                            # Look up component GUID from knowledge
                            knowledge = store.query(comp_type, "quick")
                            if knowledge.get("guids"):
                                guid = knowledge["guids"][0]
                                create_resp = await call_rhino("/gh/create-component", "POST", {
                                    "guid": guid, "x": x, "y": y
                                }, port=port)
                            else:
                                create_resp = {"success": False, "data": f"Unknown component type: {comp_type}"}

                        if create_resp.get("success"):
                            instance_guid = create_resp.get("data", {}).get("guid")
                            step_result["success"] = True
                            step_result["instance_guid"] = instance_guid
                            created_instances.append((i, instance_guid))
                            recorder.record_success(comp_type, f"Created {comp_type}", tags=["workflow"])
                        else:
                            step_result["success"] = False
                            step_result["error"] = create_resp.get("data")
                            recorder.record_failure(comp_type, f"Create {comp_type}", str(create_resp.get("data")), tags=["workflow"])

                        steps.append(step_result)

                    # Step 2: Wire components
                    wiring_results = []
                    for wire_def in wiring:
                        from_idx = wire_def.get("from")
                        to_idx = wire_def.get("to")
                        target_param = wire_def.get("target_param", "")

                        # Find instance GUIDs
                        source_guid = next((g for i, g in created_instances if i == from_idx), None)
                        target_guid = next((g for i, g in created_instances if i == to_idx), None)

                        wire_result = {"from": from_idx, "to": to_idx, "target_param": target_param}

                        if source_guid and target_guid:
                            wire_resp = await call_rhino("/gh/connect", "POST", {
                                "sourceGuid": source_guid,
                                "targetGuid": target_guid,
                                "targetParam": target_param
                            }, port=port)

                            if wire_resp.get("success"):
                                wire_result["success"] = True
                                recorder.record_success("wiring", f"Connected {from_idx}->{to_idx}:{target_param}", tags=["workflow", "wiring"])
                            else:
                                wire_result["success"] = False
                                wire_result["error"] = wire_resp.get("data")
                                recorder.record_failure("wiring", f"Connect {from_idx}->{to_idx}:{target_param}", str(wire_resp.get("data")), tags=["workflow", "wiring"])
                        else:
                            wire_result["success"] = False
                            wire_result["error"] = "Could not find source or target component"
                            recorder.record_failure("wiring", f"Connect {from_idx}->{to_idx}", "Missing component", tags=["workflow", "wiring"])

                        wiring_results.append(wire_result)

                    # Step 3: Trigger solution
                    await call_rhino("/gh/solve", "POST", {"delay": 100}, port=port)

                    # Step 4: Check for runtime errors
                    for i, instance_guid in created_instances:
                        comp_info = await call_rhino("/gh/component", "GET", {"guid": instance_guid}, port=port)
                        if comp_info.get("success"):
                            runtime_msgs = comp_info.get("data", {}).get("runtimeMessages")
                            if runtime_msgs:
                                recorder.record_discovery(
                                    components[i].get("type", "unknown"),
                                    f"Runtime message: {runtime_msgs}",
                                    tags=["runtime", "workflow"]
                                )

                    result = {
                        "success": True,
                        "data": {
                            "description": description,
                            "steps": steps,
                            "wiring": wiring_results,
                            "components_created": len(created_instances),
                            "observations_recorded": recorder._observation_count
                        }
                    }

                except Exception as e:
                    import traceback
                    recorder.record_failure("workflow", description, str(e), tags=["workflow", "exception"])
                    result = {
                        "success": False,
                        "data": f"Workflow exploration failed: {str(e)}",
                        "traceback": traceback.format_exc()
                    }

        case "gh_inspect_output":
            guid = arguments.get("guid")
            has_param = "param" in arguments
            has_output_index = "outputIndex" in arguments
            selector_error = None
            if has_param and has_output_index:
                selector_error = "selector: specify only one of param and outputIndex"
            elif has_param:
                param = arguments["param"]
                if not isinstance(param, str) or not param.strip():
                    selector_error = "param: must be a non-empty string"
            elif has_output_index:
                output_index = arguments["outputIndex"]
                if (
                    not isinstance(output_index, int)
                    or isinstance(output_index, bool)
                    or output_index < 0
                ):
                    selector_error = "outputIndex: must be a non-negative integer"

            if not guid:
                result = {"success": False, "data": "Missing required parameter: guid"}
            elif selector_error is not None:
                result = {
                    "success": False,
                    "data": {
                        "error": "invalid_arguments",
                        "name": "gh_inspect_output",
                        "fields": [selector_error],
                    },
                }
            else:
                # Call the C# endpoint for full data inspection
                inspect_arguments = {"guid": guid}
                if has_param:
                    inspect_arguments["param"] = arguments["param"]
                elif has_output_index:
                    inspect_arguments["outputIndex"] = arguments["outputIndex"]
                if "readiness_receipt_id" in arguments:
                    inspect_arguments["readiness_receipt_id"] = arguments[
                        "readiness_receipt_id"
                    ]
                result = await call_rhino("/gh/inspect-output", "GET", inspect_arguments, port=port)

        # Interactive Command Learning handlers
        case "rhino_command_interactive_start":
            command = arguments.get("command")
            if not command:
                result = {"success": False, "data": "Missing required parameter: command"}
            else:
                try:
                    # Get the current prompt BEFORE starting the command
                    # This is critical for detecting when the prompt actually changes
                    initial_prompt_response = await call_rhino("/command/prompt", "GET")
                    previous_prompt = initial_prompt_response.get("data", {}).get("prompt", "Command")

                    # Send the command
                    start_response = await call_rhino("/command/start", "POST", {"command": command})

                    # Poll until prompt changes from previous value
                    # This fixes the stale prompt bug
                    prompt_response = await _poll_for_prompt_change(
                        call_rhino,
                        previous_prompt,
                        timeout_ms=2000,
                        poll_interval_ms=100
                    )

                    # Merge the responses
                    merged = {
                        "command": command,
                        "prompt": prompt_response.get("data", {}).get("prompt", "Command"),
                        "options": prompt_response.get("data", {}).get("options", []),
                        "default_value": prompt_response.get("data", {}).get("default_value"),
                        "is_active": prompt_response.get("data", {}).get("is_active", False),
                        "objects_before": start_response.get("data", {}).get("objects_before", 0),
                        "is_complete": prompt_response.get("data", {}).get("prompt") == "Command"
                    }
                    result = {"success": True, "data": merged}
                except Exception as e:
                    result = {"success": False, "data": f"Failed to start command: {str(e)}"}

        case "rhino_command_interactive_send":
            input_text = arguments.get("input", "")
            try:
                # Get current state before sending input
                doc_response = await call_rhino("/document", "GET")
                objects_before = doc_response.get("data", {}).get("objectCount", 0)

                # Get the current prompt BEFORE sending input
                initial_prompt_response = await call_rhino("/command/prompt", "GET")
                previous_prompt = initial_prompt_response.get("data", {}).get("prompt", "Command")

                # Send the input
                await call_rhino("/command/send", "POST", {"input": input_text})

                # Poll until prompt changes from previous value
                # This fixes the stale prompt bug
                prompt_response = await _poll_for_prompt_change(
                    call_rhino,
                    previous_prompt,
                    timeout_ms=2000,
                    poll_interval_ms=100
                )

                # Get object count after
                doc_response = await call_rhino("/document", "GET")
                objects_after = doc_response.get("data", {}).get("objectCount", 0)

                prompt = prompt_response.get("data", {}).get("prompt", "Command")
                is_complete = prompt == "Command"
                objects_created = objects_after - objects_before

                merged = {
                    "input_sent": input_text,
                    "prompt": prompt,
                    "options": prompt_response.get("data", {}).get("options", []),
                    "default_value": prompt_response.get("data", {}).get("default_value"),
                    "objects_before": objects_before,
                    "objects_after": objects_after,
                    "objects_created": objects_created,
                    "is_complete": is_complete
                }

                # Add learning reminder when interactive exploration completes
                if is_complete and objects_created > 0:
                    merged["learning_reminder"] = (
                        "Interactive command completed. If you discovered new patterns "
                        "(e.g., selection workflow, unexpected options, gotchas), "
                        "record them with knowledge_record() so future Claudes benefit."
                    )

                result = {"success": True, "data": merged}
            except Exception as e:
                result = {"success": False, "data": f"Failed to send input: {str(e)}"}

        case "rhino_command_interactive_prompt":
            try:
                result = await call_rhino("/command/prompt", "GET", None, port=port)
            except Exception as e:
                result = {"success": False, "data": f"Failed to get prompt: {str(e)}"}

        case "rhino_command_interactive_cancel":
            try:
                result = await call_rhino("/command/cancel", "POST", None, port=port)
            except Exception as e:
                result = {"success": False, "data": f"Failed to cancel: {str(e)}"}

        case "rhino_learn_interactive":
            command = arguments.get("command")
            inputs = arguments.get("inputs", [])
            intent = arguments.get("intent")
            use_preselection = arguments.get("use_preselection", False)

            if not command:
                result = {"success": False, "data": "Missing required parameter: command"}
            elif not inputs:
                result = {"success": False, "data": "Missing required parameter: inputs"}
            else:
                try:
                    from .learning.command_observer import CommandObserver
                    from .learning.geometry_factory import analyze_prompt

                    # Use global observation_store to keep in-memory index in sync
                    geometry_prepared = False
                    preparation_info = None
                    actual_inputs = inputs

                    async with native_client() as client:
                        observer = CommandObserver(client, store=observation_store)

                        # FIRST: Check if objects are already selected (before starting command)
                        # Use call_rhino which is known to work correctly
                        selection_data = await call_rhino("/selection")
                        pre_selected_count = selection_data.get("count", 0)

                        # Smart learning: Check if command needs geometry
                        start_result = await observer.start_command_interactive(command)
                        first_prompt = start_result.get("prompt", "")

                        # Analyze the first prompt
                        analysis = analyze_prompt(first_prompt)

                        if analysis.get("needs_geometry"):
                            # Cancel current command to prepare
                            await observer.cancel_command_interactive()

                            if use_preselection or pre_selected_count > 0:
                                # Objects already selected - use _SelPrev (respect manual composition)
                                actual_inputs = ["_SelPrev", ""] + inputs
                                preparation_info = {
                                    "pre_selected": True,
                                    "count": pre_selected_count,
                                    "use_preselection_flag": use_preselection,
                                    "note": "Using pre-selected geometry instead of auto-creating"
                                }
                            else:
                                # No pre-selection - auto-create geometry
                                creation_cmd = analysis.get("creation_command")
                                creation_inputs = analysis.get("creation_inputs", [])

                                if creation_cmd and creation_inputs:
                                    # Create the prerequisite geometry
                                    prep_observation = await observer.execute_interactive(
                                        command=creation_cmd,
                                        inputs=creation_inputs,
                                    )

                                    if prep_observation.success and prep_observation.result.objects_created > 0:
                                        geometry_prepared = True
                                        preparation_info = {
                                            "geometry_type": analysis["geometry_type"],
                                            "command": creation_cmd,
                                            "inputs": creation_inputs,
                                            "objects_created": prep_observation.result.objects_created,
                                        }
                                        # Modify inputs to select created geometry first
                                        actual_inputs = ["_SelLast", ""] + inputs

                            # Now run the actual command
                            observation = await observer.execute_interactive(
                                command=command,
                                inputs=actual_inputs,
                                intent=intent,
                            )
                        else:
                            # No geometry needed - cancel and run normally
                            await observer.cancel_command_interactive()
                            observation = await observer.execute_interactive(
                                command=command,
                                inputs=inputs,
                                intent=intent,
                            )

                    # Build base result
                    data = {
                        "observation_id": observation.id,
                        "command": observation.command,
                        "full_syntax": observation.full_syntax,
                        "success": observation.success,
                        "objects_created": observation.result.objects_created,
                        "dialogue_steps": len(observation.dialogue),
                        "dialogue": [
                            {
                                "step": i + 1,
                                "prompt": step.prompt,
                                "options": step.options_available,
                                "default": step.default_value,
                                "input": step.input_value,
                            }
                            for i, step in enumerate(observation.dialogue)
                        ],
                        "error": observation.result.error_message,
                    }

                    # Add geometry preparation info if applicable
                    # DEBUG: Always include pre_selected_count so we can see what was detected
                    data["debug_pre_selected_count"] = pre_selected_count

                    if geometry_prepared:
                        data["geometry_prepared"] = True
                        data["preparation"] = preparation_info
                    elif preparation_info and preparation_info.get("pre_selected"):
                        # Pre-selection was used instead of auto-creating
                        data["pre_selection_used"] = True
                        data["pre_selection"] = preparation_info

                    # Check for correction or track failure
                    cmd_key = observation.command  # e.g., "-Cone"
                    if not observation.success or observation.result.objects_created == 0:
                        # Track this failure for potential future correction detection
                        error_msg = observation.result.error_message or f"Command completed but created 0 objects"
                        _track_failure(cmd_key, inputs, error_msg)
                        data["failure_tracked"] = True
                    else:
                        # Check if this success corrects a recent failure
                        correction = _check_for_correction(
                            cmd_key,
                            observation.success,
                            observation.result.objects_created
                        )
                        if correction:
                            data["correction_detected"] = True
                            data["suggested_record"] = {
                                "intent": intent or f"execute {command}",
                                "action": {
                                    "tool": "rhino_command",
                                    "params": {
                                        "command": command,
                                        "inputs": inputs,
                                    }
                                },
                                "outcome": "success",
                                "correction_of": {
                                    "params": {"inputs": correction["failed_inputs"]},
                                    "error": correction["error"],
                                }
                            }

                    # AUTO-CONSOLIDATE: Update knowledge after successful learning
                    if observation.success and observation.result.objects_created > 0:
                        try:
                            pattern = command_learner.consolidate_command(observation.command)
                            if pattern:
                                data["auto_consolidated"] = True
                                data["consolidated_modes"] = list(pattern.modes.keys()) if pattern.modes else []
                        except Exception as consolidate_error:
                            # Don't fail the whole operation if consolidation fails
                            data["auto_consolidate_error"] = str(consolidate_error)

                    result = {"success": True, "data": data}
                except Exception as e:
                    result = {"success": False, "data": f"Failed to learn interactively: {str(e)}"}

        case "rhino_learn_variations_interactive":
            command = arguments.get("command")
            input_sequences = arguments.get("input_sequences", [])
            intent = arguments.get("intent")

            if not command:
                result = {"success": False, "data": "Missing required parameter: command"}
            elif not input_sequences:
                result = {"success": False, "data": "Missing required parameter: input_sequences"}
            else:
                try:
                    from .learning.command_observer import CommandObserver
                    from .learning.geometry_factory import analyze_prompt

                    # Use global observation_store to keep in-memory index in sync
                    results_list = []
                    corrections_detected = []
                    geometry_prepared = False
                    preparation_info = None

                    async with native_client() as client:
                        observer = CommandObserver(client, store=observation_store)

                        # SMART GEOMETRY DETECTION: Check if command needs geometry ONCE
                        # before running variations
                        start_result = await observer.start_command_interactive(command)
                        first_prompt = start_result.get("prompt", "")
                        analysis = analyze_prompt(first_prompt)

                        # Cancel this probe - we'll restart for each variation
                        await observer.cancel_command_interactive()

                        if analysis.get("needs_geometry"):
                            # Create geometry ONCE for all variations
                            creation_cmd = analysis.get("creation_command")
                            creation_inputs = analysis.get("creation_inputs", [])

                            if creation_cmd and creation_inputs:
                                prep_observation = await observer.execute_interactive(
                                    command=creation_cmd,
                                    inputs=creation_inputs,
                                )

                                if prep_observation.success and prep_observation.result.objects_created > 0:
                                    geometry_prepared = True
                                    preparation_info = {
                                        "geometry_type": analysis["geometry_type"],
                                        "command": creation_cmd,
                                        "inputs": creation_inputs,
                                        "objects_created": prep_observation.result.objects_created,
                                    }

                        for inputs in input_sequences:
                            # If geometry was prepared, prepend selection
                            actual_inputs = inputs
                            if geometry_prepared:
                                actual_inputs = ["_SelLast", ""] + list(inputs)

                            observation = await observer.execute_interactive(
                                command=command,
                                inputs=actual_inputs,
                                intent=intent,
                            )

                            variation_result = {
                                "inputs": inputs,
                                "success": observation.success,
                                "objects_created": observation.result.objects_created,
                                "dialogue_steps": len(observation.dialogue),
                                "dialogue": [
                                    {
                                        "prompt": step.prompt[:60] + "..." if len(step.prompt) > 60 else step.prompt,
                                        "input": step.input_value,
                                    }
                                    for step in observation.dialogue
                                ],
                            }

                            # Check for correction or track failure
                            cmd_key = observation.command
                            if not observation.success or observation.result.objects_created == 0:
                                error_msg = observation.result.error_message or "Command completed but created 0 objects"
                                _track_failure(cmd_key, inputs, error_msg)
                                variation_result["failure_tracked"] = True
                            else:
                                correction = _check_for_correction(
                                    cmd_key,
                                    observation.success,
                                    observation.result.objects_created
                                )
                                if correction:
                                    variation_result["correction_detected"] = True
                                    corrections_detected.append({
                                        "working_inputs": inputs,
                                        "failed_inputs": correction["failed_inputs"],
                                        "error": correction["error"],
                                    })

                            results_list.append(variation_result)

                    data = {
                        "command": command,
                        "variations_tested": len(input_sequences),
                        "successful": sum(1 for r in results_list if r["success"] and r.get("objects_created", 0) > 0),
                        "results": results_list,
                    }

                    # Add geometry preparation info if applicable
                    if geometry_prepared:
                        data["geometry_prepared"] = True
                        data["preparation"] = preparation_info

                    # If any corrections were detected, suggest recording them
                    if corrections_detected:
                        data["corrections_detected"] = len(corrections_detected)
                        data["suggested_records"] = [
                            {
                                "intent": intent or f"execute {command}",
                                "action": {
                                    "tool": "rhino_command",
                                    "params": {"command": command, "inputs": c["working_inputs"]}
                                },
                                "outcome": "success",
                                "correction_of": {
                                    "params": {"inputs": c["failed_inputs"]},
                                    "error": c["error"],
                                }
                            }
                            for c in corrections_detected
                        ]

                    # AUTO-CONSOLIDATE: Update knowledge after learning variations
                    if data["successful"] > 0:
                        try:
                            pattern = command_learner.consolidate_command(command)
                            if pattern:
                                data["auto_consolidated"] = True
                                data["consolidated_modes"] = list(pattern.modes.keys()) if pattern.modes else []
                        except Exception as consolidate_error:
                            data["auto_consolidate_error"] = str(consolidate_error)

                    result = {"success": True, "data": data}
                except Exception as e:
                    result = {"success": False, "data": f"Failed to learn variations: {str(e)}"}

        case "rhino_analyze_prompt":
            prompt = arguments.get("prompt")
            if not prompt:
                result = {"success": False, "data": "Missing required parameter: prompt"}
            else:
                try:
                    from .learning.geometry_factory import analyze_prompt
                    analysis = analyze_prompt(prompt)
                    result = {"success": True, "data": analysis}
                except Exception as e:
                    result = {"success": False, "data": f"Failed to analyze prompt: {str(e)}"}

        case "rhino_prepare_geometry":
            geometry_type = arguments.get("geometry_type")
            if not geometry_type:
                result = {"success": False, "data": "Missing required parameter: geometry_type"}
            else:
                try:
                    from .learning.geometry_factory import get_geometry_for_type
                    creation_info = get_geometry_for_type(geometry_type, command_learner.knowledge_store)

                    if not creation_info.get("success"):
                        result = {"success": False, "data": creation_info.get("error", "Unknown error")}
                    else:
                        # Execute the creation command
                        cmd = creation_info["command"]
                        inputs = creation_info["inputs"]

                        async with native_client() as client:
                            from .learning.command_observer import CommandObserver
                            observer = CommandObserver(client, store=observation_store)

                            observation = await observer.execute_interactive(
                                command=cmd,
                                inputs=inputs,
                            )

                            result = {
                                "success": True,
                                "data": {
                                    "geometry_type": geometry_type,
                                    "command_used": cmd,
                                    "inputs_used": inputs,
                                    "objects_created": observation.result.objects_created,
                                    "source": creation_info["source"],
                                    "hint": "Use _SelLast to select the created geometry"
                                }
                            }
                except Exception as e:
                    result = {"success": False, "data": f"Failed to prepare geometry: {str(e)}"}

        # =====================================================================
        # Pattern Memory Tools (Phase 2 Meta-Learning)
        # =====================================================================
        case "gh_query_patterns":
            from rook.learning.pattern_store import PatternStore
            try:
                # Enable JIT verification (Phase 3)
                store = PatternStore(auto_save=False, enable_evolution=False, verify_on_search=True)
                intent = arguments.get("intent")
                symptoms = arguments.get("symptoms")
                tags = arguments.get("tags")
                components = arguments.get("components")
                depth = arguments.get("depth", "context")
                limit = arguments.get("limit", 3)
                pattern_type = arguments.get("pattern_type", "all")

                patterns = store.search(
                    intent=intent,
                    symptoms=symptoms,
                    tags=tags,
                    components=components,
                    pattern_type=pattern_type,
                    limit=limit,
                    verify=True,  # JIT verification enabled
                )

                results = []
                # Track verification summary (Phase 3)
                verification_summary = {"verified": 0, "stale": 0, "unverifiable": 0, "no_citations": 0}

                for p in patterns:
                    # Count verification status
                    status = p.verification_status
                    if status in verification_summary:
                        verification_summary[status] += 1

                    if depth == "quick":
                        results.append({
                            "pattern_id": p.pattern_id,
                            "name": p.name,
                            "solution_brief": p.solution_brief,
                            "success_rate": p.success_rate(),
                            "verification": p.verification_to_dict(),  # Phase 3
                        })
                    elif depth == "context":
                        entry = {
                            "pattern_id": p.pattern_id,
                            "name": p.name,
                            "solution_brief": p.solution_brief,
                            "solution_principle": p.solution_principle,
                            "preconditions": p.preconditions,
                            "anti_patterns": p.anti_patterns[:2] if p.anti_patterns else [],
                            "success_rate": p.success_rate(),
                            "links": p.links,
                            "verification": p.verification_to_dict(),  # Phase 3
                        }
                        # Surface curriculum summary without full graph cost
                        curriculum = (p.graph or {}).get("curriculum", [])
                        if curriculum:
                            entry["curriculum_summary"] = {
                                "step_count": len(curriculum),
                                "steps": [
                                    {"step": s.get("step", "?"), "title": s.get("title", "")}
                                    for s in curriculum
                                ],
                            }
                        results.append(entry)
                    else:  # full
                        full_data = p.to_dict()
                        full_data["verification"] = p.verification_to_dict()  # Phase 3
                        results.append(full_data)

                # Also search UnifiedStore for teaching notes
                teaching_results = []
                if pattern_type in ("teaching", "all"):
                    try:
                        unified_store = get_unified_store()
                        teaching_tier = "context" if depth in ("context", "quick") else "raw"
                        teaching_notes = unified_store.search(
                            intent=intent,
                            tags=tags,
                            components=components,
                            note_type="teaching",
                            tier=teaching_tier,
                            limit=limit,
                        )
                        for t in teaching_notes:
                            teaching_results.append({
                                "note_id": t.get("note_id"),
                                "note_type": "teaching",
                                "name": t.get("name"),
                                "brief": t.get("brief"),
                                "solution_principle": t.get("solution_principle", "")[:500],
                                "components": t.get("components", []),
                                "tags": t.get("tags", []),
                                "keywords": t.get("keywords", []),
                            })
                    except Exception as te:
                        logger.debug(f"Teaching note search skipped: {te}")

                result = {
                    "success": True,
                    "data": {
                        "patterns": results,
                        "teaching": teaching_results,
                        "count": len(results) + len(teaching_results),
                        "query": {"intent": intent, "symptoms": symptoms, "tags": tags},
                        "verification_summary": verification_summary,  # Phase 3
                    }
                }
            except Exception as e:
                result = {"success": False, "data": f"Pattern query failed: {str(e)}"}

        case "gh_add_pattern":
            from rook.learning.pattern_store import PatternStore
            from rook.learning.pattern_memory import PatternNote
            from rook.learning.dspy_modules import PatternMetadataExtractor
            from datetime import datetime as dt

            name = arguments.get("name")
            solution_description = arguments.get("solution_description")
            session_id = arguments.get("session_id")
            entry_range = arguments.get("entry_range")
            components = arguments.get("components", [])
            skip_evolution = arguments.get("skip_evolution", False)

            if not name or not solution_description:
                result = {"success": False, "data": "Missing required: name and solution_description"}
            else:
                try:
                    store = PatternStore(auto_save=True, enable_evolution=not skip_evolution)

                    # Extract metadata via DSPy
                    extractor = PatternMetadataExtractor()
                    extraction = extractor(
                        solution_description=solution_description,
                        session_context=f"Session: {session_id}" if session_id else "",
                        components_involved=components,
                    )

                    # Create pattern
                    pattern = PatternNote(
                        name=name,
                        solution_brief=extraction.solution_brief or solution_description[:100],
                        solution_principle=extraction.solution_principle or solution_description,
                        trigger_intents=extraction.trigger_intents or [],
                        trigger_symptoms=extraction.trigger_symptoms or [],
                        tags=extraction.tags or [],
                        preconditions=extraction.preconditions or [],
                        components_needed=components,
                        created_from="manual",
                    )

                    # Add citation if session provided
                    if session_id:
                        pattern.citations.append({
                            "session_id": session_id,
                            "entry_range": entry_range or [],
                            "outcome": "success",
                            "timestamp": dt.now().isoformat(),
                        })

                    # Add with evolution
                    pattern = store.add(pattern, skip_evolution=skip_evolution)

                    result = {
                        "success": True,
                        "data": {
                            "pattern_id": pattern.pattern_id,
                            "name": pattern.name,
                            "links_created": len(pattern.links),
                            "tags": pattern.tags,
                            "evolution_enabled": not skip_evolution,
                        }
                    }
                except Exception as e:
                    result = {"success": False, "data": f"Failed to add pattern: {str(e)}"}

        case "gh_pattern_links":
            from rook.learning.pattern_store import PatternStore
            try:
                store = PatternStore(auto_save=False, enable_evolution=False)
                pattern_id = arguments.get("pattern_id")
                depth = arguments.get("depth", 1)

                pattern = store.get(pattern_id)
                if not pattern:
                    result = {"success": False, "data": f"Pattern {pattern_id} not found"}
                else:
                    data = {
                        "pattern": {
                            "id": pattern.pattern_id,
                            "name": pattern.name,
                            "brief": pattern.solution_brief,
                            "tags": pattern.tags,
                        },
                        "neighbors": [],
                    }

                    # Get direct neighbors
                    for neighbor in store.get_neighbors(pattern_id):
                        neighbor_data = {
                            "id": neighbor.pattern_id,
                            "name": neighbor.name,
                            "brief": neighbor.solution_brief,
                            "tags": neighbor.tags,
                            "depth": 1,
                        }

                        # Depth 2: get neighbors of neighbors
                        if depth > 1:
                            neighbor_data["neighbors"] = [
                                {"id": n.pattern_id, "name": n.name}
                                for n in store.get_neighbors(neighbor.pattern_id)
                                if n.pattern_id != pattern_id
                            ]

                        data["neighbors"].append(neighbor_data)

                    result = {"success": True, "data": data}
            except Exception as e:
                result = {"success": False, "data": f"Failed to get pattern links: {str(e)}"}

        case "gh_record_pattern_use":
            from rook.learning.pattern_store import PatternStore
            try:
                store = PatternStore(auto_save=True, enable_evolution=False)
                pattern_id = arguments.get("pattern_id")
                success = arguments.get("success")
                session_id = arguments.get("session_id")
                notes = arguments.get("notes")

                if not pattern_id or success is None:
                    result = {"success": False, "data": "Missing required: pattern_id and success"}
                else:
                    pattern = store.record_use(
                        pattern_id=pattern_id,
                        success=success,
                        session_id=session_id,
                        notes=notes,
                    )

                    if pattern:
                        result = {
                            "success": True,
                            "data": {
                                "pattern_id": pattern_id,
                                "times_used": pattern.times_used,
                                "times_succeeded": pattern.times_succeeded,
                                "success_rate": pattern.success_rate(),
                            }
                        }
                    else:
                        result = {"success": False, "data": f"Pattern {pattern_id} not found"}
            except Exception as e:
                result = {"success": False, "data": f"Failed to record use: {str(e)}"}

        case "gh_pattern_stats":
            from rook.learning.pattern_store import PatternStore
            try:
                store = PatternStore(auto_save=False, enable_evolution=False)
                stats = store.stats()
                result = {"success": True, "data": stats}
            except Exception as e:
                result = {"success": False, "data": f"Failed to get stats: {str(e)}"}

        case "metrics_summary":
            from rook.learning.metrics_store import get_metrics_store
            try:
                store = get_metrics_store()
                result = {"success": True, "data": store.get_summary()}
            except Exception as e:
                result = {"success": False, "data": f"Failed to get metrics: {str(e)}"}

        case "metrics_dashboard":
            # Return dashboard URL (started on demand)
            try:
                from rook.monitoring.dashboard_server import ensure_dashboard_running
                url = await ensure_dashboard_running()
                result = {"success": True, "data": {"url": url, "message": f"Dashboard running at {url}"}}
            except Exception as e:
                result = {"success": False, "data": f"Failed to start dashboard: {str(e)}"}

        # ── UV Texture Mapping ────────────────────────────────

        # ── Game Export Pipeline ──────────────────────────────

        # ---- Agent System ----
        case "spawn_agent":
            result = await _handle_spawn_agent(arguments)

        case "plan_and_execute":
            result = await _handle_plan_and_execute(arguments)

        case "agent_status":
            result = _handle_agent_status(arguments)

        case "agent_abort":
            result = _handle_agent_abort(arguments)

        case "agent_answer":
            result = _handle_agent_answer(arguments)

        # ─── Scene Graph / Spatial Intelligence ───────────────────
        case "scene_graph":
            action = str(arguments.get("action") or "graph").strip()
            if action == "geometry_features":
                payload: dict[str, Any] = {
                    "objectIds": arguments.get("object_ids") or [],
                }
                if arguments.get("max_objects") is not None:
                    payload["maxObjects"] = int(arguments["max_objects"])
                result = await call_rhino("/scene/graph/geometry/features", "POST", payload, port=port)
            else:
                depth = str(arguments.get("depth") or "compact").strip().lower()
                raw_sg = await call_rhino("/scene/graph", "GET", {"depth": depth}, port=port)
                result = _guard_scene_graph_payload(raw_sg, depth)

        case "scene_context" | "scene_stats":
            object_ids = arguments.get("object_ids", [])
            if name == "scene_context" and not object_ids:
                result = {"success": False, "data": "Missing object_ids parameter"}
            else:
                from .scene.scene_graph import get_scene_graph
                sg = get_scene_graph()
                sync = name == "scene_stats" or arguments.get("sync", True)
                refresh = await sg.sync(port=port) if sync else None
                if refresh and not refresh["synced"]:
                    result = {"success": False, "data": refresh["error"]}
                else:
                    data = sg.get_stats() if name == "scene_stats" else sg.get_context(object_ids)
                    result = {"success": True, "data": data}

        case "scene_query":
            query_args = {k: v for k, v in arguments.items() if k != "port"}
            result = await call_rhino("/scene/graph/query", "POST", query_args, port=port)

        case "scene_exact_neighbors":
            object_ids = arguments.get("object_ids", [])
            if not object_ids:
                result = {"success": False, "data": "Missing object_ids parameter"}
            else:
                from .scene.scene_graph import get_scene_graph
                from .scene.exact_projection import get_exact_projector
                sg = get_scene_graph()
                projector = get_exact_projector(sg)
                payload = await projector.project(
                    object_ids,
                    candidate_scope=arguments.get("candidate_scope", "broad_phase_default"),
                    port=port,
                )
                if not payload.get("success", True):
                    result = {"success": False, "data": payload.get("error", "exact projection failed")}
                else:
                    result = {"success": True, "data": payload}

        case "scene_refine_containment":
            object_ids = arguments.get("object_ids", [])
            if not object_ids:
                result = {"success": False, "data": "Missing object_ids parameter"}
            else:
                from .scene.scene_graph import get_scene_graph
                from .scene.containment_refinement import get_containment_refiner
                sg = get_scene_graph()
                refiner = get_containment_refiner(sg)
                payload = await refiner.refine(object_ids, port=port)
                if not payload.get("success", True):
                    result = {"success": False, "data": payload.get("error", "containment refine failed")}
                else:
                    result = {"success": True, "data": payload}

        case "scene_project_bim_relationships":
            sidecar_path = arguments.get("sidecar_path")
            if not sidecar_path:
                result = {"success": False, "data": {
                    "success": False,
                    "error": "bim_projection_invalid_sidecar",
                    "message": "Missing required sidecar_path parameter.",
                }}
            else:
                from .scene.bim_relationship_projection import (
                    BimProjectionValidationError,
                    project_bim_relationships_for_tool,
                )
                try:
                    payload = await project_bim_relationships_for_tool(
                        sidecar_path,
                        object_ids=arguments.get("object_ids"),
                        category_filters=arguments.get("category_filters"),
                        include_rooms=arguments.get("include_rooms", True),
                        include_levels=arguments.get("include_levels", True),
                        port=port,
                    )
                except BimProjectionValidationError as exc:
                    payload = {
                        "success": False,
                        "error": "bim_projection_invalid_sidecar",
                        "message": str(exc),
                    }
                if payload.get("success") is False:
                    result = {"success": False, "data": payload}
                else:
                    result = {"success": True, "data": payload}

        case "scene_project_relationship_facts":
            from .scene.relationship_fact_projection import project_relationship_facts_for_tool

            payload = await project_relationship_facts_for_tool(
                graph_source=arguments.get("graph_source"),
                graph_revision=arguments.get("graph_revision"),
                poses=arguments.get("poses"),
                object_ids=arguments.get("object_ids"),
                source_mode=arguments.get("source_mode", "authored_graph_user_strings"),
                strict=arguments.get("strict", False),
                port=port,
            )
            if payload.get("success") is False:
                result = {"success": False, "data": payload}
            else:
                result = {"success": True, "data": payload}

        case "scene_semantic_relationships":
            from .scene.scene_graph import get_scene_graph
            from .scene.semantic_relationship_inspector import query_semantic_relationships

            payload = query_semantic_relationships(
                get_scene_graph(),
                object_ids=arguments.get("object_ids"),
                graph_source=arguments.get("graph_source"),
                graph_revision=arguments.get("graph_revision"),
                poses=arguments.get("poses"),
                relationship_types=arguments.get("relationship_types"),
                status=arguments.get("status"),
                provenance=arguments.get("provenance"),
                direction=arguments.get("direction", "both"),
            )
            if payload.get("success") is False:
                result = {"success": False, "data": payload}
            else:
                result = {"success": True, "data": payload}

        case "scene_relationship_evidence":
            from .scene.relationship_geometry_evidence import query_relationship_evidence_for_tool

            payload = await query_relationship_evidence_for_tool(
                object_ids=arguments.get("object_ids"),
                graph_source=arguments.get("graph_source"),
                graph_revision=arguments.get("graph_revision"),
                poses=arguments.get("poses"),
                relationship_types=arguments.get("relationship_types"),
                relationship_fact_ids=arguments.get("relationship_fact_ids"),
                tolerance_m=arguments.get("tolerance_m", 0.01),
                port=port,
            )
            if payload.get("success") is False:
                result = {"success": False, "data": payload}
            else:
                result = {"success": True, "data": payload}

        case "scene_relationship_profile":
            from .scene.relationship_profile import resolve_relationship_profile

            payload = resolve_relationship_profile(project_root=arguments.get("project_root"))
            if payload.get("success") is False:
                result = {"success": False, "data": payload}
            else:
                result = {"success": True, "data": payload}

        case "scene_object_semantic_context":
            from .scene.object_semantic_context import query_object_semantic_context
            from .scene.scene_graph import get_scene_graph

            payload = query_object_semantic_context(
                get_scene_graph(),
                object_ids=arguments.get("object_ids"),
                graph_source=arguments.get("graph_source"),
                graph_revision=arguments.get("graph_revision"),
                poses=arguments.get("poses"),
                relationship_types=arguments.get("relationship_types"),
                status=arguments.get("status"),
                provenance=arguments.get("provenance"),
                direction=arguments.get("direction", "both"),
                max_groups=arguments.get("max_groups"),
                max_facts_per_group=arguments.get("max_facts_per_group"),
                project_root=arguments.get("project_root"),
            )
            if payload.get("success") is False:
                result = {"success": False, "data": payload}
            else:
                result = {"success": True, "data": payload}

        case "scene_bim_facts":
            from .scene.scene_graph import get_scene_graph
            from .scene.bim_facts_query import query_bim_facts

            sg = get_scene_graph()
            payload = query_bim_facts(
                sg,
                mode=arguments.get("mode", ""),
                object_ids=arguments.get("object_ids"),
                room_id=arguments.get("room_id"),
                room_name=arguments.get("room_name"),
                level_name=arguments.get("level_name"),
                host_object_id=arguments.get("host_object_id"),
                detail=arguments.get("detail", "compact"),
                limit=arguments.get("limit"),
                sample_limit=arguments.get("sample_limit"),
            )
            if payload.get("success") is False:
                result = {"success": False, "data": payload}
            else:
                result = {"success": True, "data": payload}

        case "scene_classify":
            classify_args = {k: v for k, v in arguments.items() if k != "port"}
            result = await call_rhino("/scene/graph/classify", "POST", classify_args, port=port)

        case "scene_overlay":
            overlay_args = {k: v for k, v in arguments.items() if k != "port"}
            result = await call_rhino("/scene/graph/overlay", "POST", overlay_args, port=port)

        # ── RoadCreator (RookRoads plugin) ─────────────────────────────────────

        case "rc_ping":
            result = await call_rhino("/rc/ping", port=port)

        case "rc_standards":
            result = await call_rhino("/rc/standards/categories", port=port)

        case "rc_roads":
            result = await call_rhino("/rc/roads", port=port)

        case "rc_clothoid":
            result = await call_rhino("/rc/alignment/clothoid", "POST", arguments, port=port)

        case "rc_cubic_parabola":
            result = await call_rhino("/rc/alignment/cubic-parabola", "POST", arguments, port=port)

        case "rc_vertical_curve":
            result = await call_rhino("/rc/alignment/vertical-curve", "POST", arguments, port=port)

        case "rc_assemble_route":
            result = await call_rhino("/rc/alignment/assemble-route", "POST", arguments, port=port)

        case "rc_cross_section":
            result = await call_rhino("/rc/road/cross-section", "POST", arguments, port=port)

        case "rc_road_3d":
            result = await call_rhino("/rc/road/3d", "POST", arguments, port=port)

        case "rc_extract_offsets":
            result = await call_rhino("/rc/extract-offsets", "POST", arguments, port=port)

        # ── RoadCreator — Urban Design ────────────────────────────────────────
        case "rc_sidewalk_profile":
            result = await call_rhino("/rc/urban/sidewalk-profile", "POST", arguments, port=port)

        case "rc_roundabout_params":
            result = await call_rhino("/rc/urban/roundabout-params", "POST", arguments, port=port)

        case "rc_crossing_params":
            result = await call_rhino("/rc/urban/crossing-params", "POST", arguments, port=port)

        # ── RoadCreator — Accessories ─────────────────────────────────────────
        case "rc_guardrail_profile":
            result = await call_rhino("/rc/accessories/guardrail-profile", port=port)

        case "rc_pole_spacing":
            result = await call_rhino("/rc/accessories/pole-spacing", "POST", arguments, port=port)

        case "rc_concrete_barrier_profile":
            result = await call_rhino("/rc/accessories/concrete-barrier-profile", port=port)

        case "rc_deltablok_profile":
            result = await call_rhino("/rc/accessories/deltablok-profile", "POST", arguments, port=port)

        # ── RoadCreator — Verge & Slopes ──────────────────────────────────────
        case "rc_verge_profile":
            result = await call_rhino("/rc/verge/profile", "POST", arguments, port=port)

        case "rc_slope_profile":
            result = await call_rhino("/rc/slope/profile", "POST", arguments, port=port)

        # ── RoadCreator — Standards ───────────────────────────────────────────
        case "rc_widening":
            result = await call_rhino("/rc/standards/widening", "POST", arguments, port=port)

        # ── RoadCreator — Terrain ─────────────────────────────────────────────
        case "rc_terrain_profile":
            result = await call_rhino("/rc/terrain/profile-points", "POST", arguments, port=port)

        case "rc_contour_levels":
            result = await call_rhino("/rc/terrain/contour-levels", "POST", arguments, port=port)

        # ── RoadCreator — Footprint ───────────────────────────────────────────
        case "rc_validate_profile":
            result = await call_rhino("/rc/footprint/validate-profile", "POST", arguments, port=port)

        case "rc_validate_style_set":
            result = await call_rhino("/rc/footprint/validate-style-set", "POST", arguments, port=port)

        # ── RoadCreator — Parametric Geometry (document-mutating) ─────────────
        case "rc_sidewalk":
            result = await call_rhino("/rc/geometry/sidewalk", "POST", arguments, port=port)

        case "rc_guardrail":
            result = await call_rhino("/rc/geometry/guardrail", "POST", arguments, port=port)

        case "rc_crossing":
            result = await call_rhino("/rc/geometry/crossing", "POST", arguments, port=port)

        case "rc_slopes":
            result = await call_rhino("/rc/geometry/slopes", "POST", arguments, port=port)

        case "rc_longitudinal_profile":
            result = await call_rhino("/rc/geometry/longitudinal-profile", "POST", arguments, port=port)

        case "rc_road_footprint":
            result = await call_rhino("/rc/geometry/road-footprint", "POST", arguments, port=port)

        # ── RoadCreator — Network Topology ────────────────────────────────────
        case "rc_resolve_edges":
            result = await call_rhino("/rc/network/resolve-edges", "POST", arguments, port=port)

        case "rc_apply_intersection_ownership":
            result = await call_rhino("/rc/network/apply-intersection-ownership", "POST", arguments, port=port)

        case "rc_apply_sidewalk_ownership":
            result = await call_rhino("/rc/network/apply-sidewalk-ownership", "POST", arguments, port=port)

        case "rc_sidewalk_corners":
            result = await call_rhino("/rc/geometry/sidewalk-corners", "POST", arguments, port=port)

        # ── RoadCreator — Profile Builder ─────────────────────────────────────
        case "rc_build_profile":
            result = await call_rhino("/rc/profile/build", "POST", arguments, port=port)

        case "rc_validate_road_profile":
            result = await call_rhino("/rc/profile/validate", "POST", arguments, port=port)

        case "rc_store_road_profile":
            result = await call_rhino("/rc/profile/store", "POST", arguments, port=port)

        case "rc_project_offset_profile":
            result = await call_rhino("/rc/profile/project-offset", "POST", arguments, port=port)

        case "rc_get_road_profile":
            result = await call_rhino("/rc/profile/get", "POST", arguments, port=port)

        case "rc_list_road_profiles":
            result = await call_rhino("/rc/profile/list", port=port)

        # ─── Vision (PR-6) ───────────────────────────────────────────────
        # Path-param tools URL-encode artifact_id with safe="" so /, ?,
        # and # cannot alter routing before reaching the managed
        # validation boundary (VisionHandler.RequireArtifactId). The
        # single-segment native matcher [^/]+ still admits any
        # non-slash string; encoding keeps the string intact end-to-end.
        case "rhino_vision_artifacts":
            # GET /vision/artifacts — the native route folds query params
            # into the dispatch body server-side. call_rhino's GET
            # variant doesn't send a body, so we convert the filter
            # arguments to query string here.
            from urllib.parse import urlencode as _urlencode
            _params = {}
            if "kind" in arguments:
                _params["kind"] = arguments["kind"]
            if "approved" in arguments:
                # Only map real Python bools to the native-expected
                # 'true'/'false'. Non-bool values (strings, ints,
                # anything coerced by an LLM) pass through as
                # ``str(value)`` so native can apply its own
                # validation — the route accepts 'true'/'false'/'1'/'0'
                # and rejects anything else with a clear envelope.
                # Python truthiness would otherwise turn the string
                # "false" or "0" into "true", flipping the filter.
                _approved_val = arguments["approved"]
                if isinstance(_approved_val, bool):
                    _params["approved"] = "true" if _approved_val else "false"
                else:
                    _params["approved"] = str(_approved_val)
            if "limit" in arguments:
                _params["limit"] = str(arguments["limit"])
            _endpoint = "/vision/artifacts"
            if _params:
                _endpoint = f"{_endpoint}?{_urlencode(_params)}"
            result = await call_rhino(_endpoint, port=port)

        case "rhino_vision_get_artifact":
            _encoded, _err = _encode_vision_artifact_id(
                arguments.get("artifact_id", "")
            )
            if _err is not None:
                result = _err
            else:
                result = await call_rhino(
                    f"/vision/artifacts/{_encoded}", port=port
                )

        case "rhino_vision_approve":
            _encoded, _err = _encode_vision_artifact_id(
                arguments.get("artifact_id", "")
            )
            if _err is not None:
                result = _err
            else:
                result = await call_rhino(
                    f"/vision/artifacts/{_encoded}/approve", "POST", {}, port=port
                )

        case "rhino_vision_delete_artifact":
            _encoded, _err = _encode_vision_artifact_id(
                arguments.get("artifact_id", "")
            )
            if _err is not None:
                result = _err
            else:
                result = await call_rhino(
                    f"/vision/artifacts/{_encoded}", "DELETE", port=port
                )

        case "rhino_vision_presentation":
            action = arguments.get("action", "")
            result = await call_rhino(
                "/vision/presentation", "POST", {"action": action}, port=port
            )

        case "rhino_2d_to_3d_models":
            from urllib.parse import urlencode as _urlencode
            _params = {}
            if "include_experimental" in arguments:
                _value = arguments["include_experimental"]
                _params["include_experimental"] = "true" if _value is True else "false" if _value is False else str(_value)
            if "include_hidden" in arguments:
                _value = arguments["include_hidden"]
                _params["include_hidden"] = "true" if _value is True else "false" if _value is False else str(_value)
            _endpoint = "/reconstruction/2d-to-3d/models"
            if _params:
                _endpoint = f"{_endpoint}?{_urlencode(_params)}"
            result = await call_rhino(_endpoint, "GET", None, port=port)

        case "rhino_2d_to_3d_jobs":
            from urllib.parse import quote as _quote_recon_jobs
            if "limit" in arguments:
                _raw_limit = arguments["limit"]
                if _raw_limit is None:
                    _endpoint = "/reconstruction/2d-to-3d/jobs"
                else:
                    _limit_str = str(_raw_limit)
                    _endpoint = f"/reconstruction/2d-to-3d/jobs?limit={_quote_recon_jobs(_limit_str, safe='')}"
            else:
                _endpoint = "/reconstruction/2d-to-3d/jobs"
            result = await call_rhino(_endpoint, "GET", None, port=port)

        case "rhino_2d_to_3d_status":
            _encoded, _err = _encode_reconstruction_job_id(arguments.get("job_id", ""))
            if _err is not None:
                result = _err
            else:
                result = await call_rhino(
                    f"/reconstruction/2d-to-3d/jobs/{_encoded}", "GET", None, port=port
                )

        case "rhino_2d_to_3d_cancel":
            _encoded, _err = _encode_reconstruction_job_id(arguments.get("job_id", ""))
            if _err is not None:
                result = _err
            else:
                result = await call_rhino(
                    f"/reconstruction/2d-to-3d/jobs/{_encoded}/cancel", "POST", {}, port=port
                )

        case "rhino_2d_to_3d_result":
            _encoded, _err = _encode_reconstruction_job_id(arguments.get("job_id", ""))
            if _err is not None:
                result = _err
            else:
                result = await call_rhino(
                    f"/reconstruction/2d-to-3d/jobs/{_encoded}/result", "GET", None, port=port
                )

        # --- RookBIM (Revit bridge, Phase 1) ---
        # --- RookCAD (AutoCAD / Rhino.Inside.AutoCAD bridge, Slice 1 + 2) ---
        case "rookbim_export_preset_to_rhino":
            from . import rookbim_export_to_rhino
            from .scene.bim_facts_query import query_bim_facts
            from .scene.bim_relationship_projection import (
                BimProjectionValidationError,
                project_bim_relationships_for_tool,
            )
            from .scene.scene_graph import get_scene_graph

            def _query_bim_facts_for_workflow(**kwargs):
                return query_bim_facts(get_scene_graph(), **kwargs)

            workflow_arguments = dict(arguments)
            if port is not None:
                workflow_arguments["port"] = port
            payload = await rookbim_export_to_rhino.export_preset_to_rhino(
                workflow_arguments,
                call_rhino_fn=call_rhino,
                project_relationships_fn=project_bim_relationships_for_tool,
                query_bim_facts_fn=_query_bim_facts_for_workflow,
                projection_exception_types=(BimProjectionValidationError,),
            )
            if payload.get("success") is False:
                result = {"success": False, "data": payload}
            else:
                result = {"success": True, "data": payload}

        case "rookbim_select_from_rhino":
            from . import rookbim_select_from_rhino

            workflow_arguments = dict(arguments)
            if port is not None:
                workflow_arguments["port"] = port
            payload = await rookbim_select_from_rhino.select_from_rhino(
                workflow_arguments,
                call_rhino_fn=call_rhino,
            )
            if payload.get("success") is False:
                result = {"success": False, "data": payload}
            else:
                result = {"success": True, "data": payload}

        # ─── Vision Video (PR-V4) ────────────────────────────────────
        # All seven calls pass explicit method + data so the wire
        # request matches the dispatcher's transform output. The parity
        # tests normalize (endpoint, method, data, port) before
        # comparing — server passes port as kwarg, dispatcher passes
        # it positionally — so the parity is on the request shape, not
        # the Python call shape. Path-param tools URL-encode job_id
        # and pre-reject slash/backslash before any HTTP touch — same
        # posture as rhino_vision_get_artifact / _approve / _delete.
        # rhino_video_jobs builds the ?limit query manually so explicit
        # null/empty/garbage all reach managed unchanged (call_rhino's
        # GET-params builder would silently drop None).
        case "rhino_image_status" | "rhino_image_result" | "rhino_image_cancel":
            _encoded, _err = _encode_video_job_id(arguments.get("job_id", ""))
            if _err is not None:
                result = _err
            else:
                _suffix = {"rhino_image_status": "", "rhino_image_result": "/result", "rhino_image_cancel": "/cancel"}[name]
                _method = "POST" if name == "rhino_image_cancel" else "GET"
                _body = {} if name == "rhino_image_cancel" else None
                result = await call_rhino(f"/vision/image/jobs/{_encoded}{_suffix}", _method, _body, port=port)

        case "rhino_image_jobs":
            from urllib.parse import quote as _quote_image
            _endpoint = "/vision/image/jobs"
            if "limit" in arguments:
                _raw_limit = arguments["limit"]
                _limit_str = "" if _raw_limit is None else str(_raw_limit)
                _endpoint += f"?limit={_quote_image(_limit_str, safe='')}"
            result = await call_rhino(_endpoint, "GET", None, port=port)

        case "rhino_video_status":
            _encoded, _err = _encode_video_job_id(arguments.get("job_id", ""))
            if _err is not None:
                result = _err
            else:
                result = await call_rhino(
                    f"/vision/video/jobs/{_encoded}", "GET", None, port=port
                )

        case "rhino_video_cancel":
            _encoded, _err = _encode_video_job_id(arguments.get("job_id", ""))
            if _err is not None:
                result = _err
            else:
                result = await call_rhino(
                    f"/vision/video/jobs/{_encoded}/cancel", "POST", {}, port=port
                )

        case "rhino_video_result":
            _encoded, _err = _encode_video_job_id(arguments.get("job_id", ""))
            if _err is not None:
                result = _err
            else:
                result = await call_rhino(
                    f"/vision/video/jobs/{_encoded}/result", "GET", None, port=port
                )

        case "rhino_video_jobs":
            from urllib.parse import quote as _quote_v4
            if "limit" in arguments:
                _raw_limit = arguments["limit"]
                _limit_str = "" if _raw_limit is None else str(_raw_limit)
                _endpoint = f"/vision/video/jobs?limit={_quote_v4(_limit_str, safe='')}"
            else:
                _endpoint = "/vision/video/jobs"
            result = await call_rhino(_endpoint, "GET", None, port=port)

        case _:
            result = {"success": False, "data": f"Unknown tool: {name}"}

    return await _finalize_tool_dispatch(
        name, _tool_name, arguments, result, _t0, _time.perf_counter
    )


DEFAULT_SCENE_GRAPH_MAX_EDGES = 5000
DEFAULT_SCENE_GRAPH_MAX_BYTES = 1_000_000
DEFAULT_MAX_MCP_WIRE_BYTES = 1_800_000


def _resolve_max_mcp_wire_bytes() -> int:
    raw = os.environ.get("ROOK_MCP_MAX_WIRE_BYTES", "").strip()
    if raw:
        try:
            val = int(raw)
            if val > 0:
                return val
        except ValueError:
            pass
    return DEFAULT_MAX_MCP_WIRE_BYTES


def _guard_scene_graph_payload(result: dict[str, Any], depth: str) -> dict[str, Any]:
    if not result.get("success"):
        return result
    data = result.get("data")
    if not isinstance(data, dict):
        return result
    if depth == "summary" and "edges" not in data:
        return result
    edges_val = data.get("edges")
    nodes_val = data.get("nodes")
    edge_count = (
        len(edges_val)
        if isinstance(edges_val, list)
        else int(data.get("edgeCount") or data.get("edge_count") or 0)
    )
    node_count = (
        len(nodes_val)
        if isinstance(nodes_val, list)
        else int(data.get("nodeCount") or data.get("node_count") or 0)
    )
    payload_bytes = len(json.dumps(data, separators=(",", ":"), default=str).encode("utf-8"))
    if edge_count > DEFAULT_SCENE_GRAPH_MAX_EDGES or payload_bytes > DEFAULT_SCENE_GRAPH_MAX_BYTES:
        return {
            "success": False,
            "data": {
                "errorCode": "payload_too_large",
                "error": (
                    f"Scene graph response at depth='{depth}' exceeds the MCP safety cap "
                    f"({node_count} nodes, {edge_count} edges, {payload_bytes} bytes)."
                ),
                "depth": depth,
                "node_count": node_count,
                "edge_count": edge_count,
                "sequence": data.get("sequence"),
                "profile": data.get("profile"),
                "payload_bytes": payload_bytes,
                "max_edges": DEFAULT_SCENE_GRAPH_MAX_EDGES,
                "max_bytes": DEFAULT_SCENE_GRAPH_MAX_BYTES,
                "nextAction": (
                    "Use depth='summary' or call scene_query with layer, object_ids, or bbox filters."
                ),
            },
        }
    return result


def _format_tool_result(result: dict[str, Any], *, compact: bool = False) -> list[TextContent]:
    """Render an internal ``{success, data}`` envelope into the public MCP wire text.

    THIS IS THE ONE PLACE the internal dispatcher envelope becomes public tool output,
    and the two shapes are NOT interchangeable:

      - success -> the text is ``json.dumps(data)`` -- the ``data`` ONLY (the
        ``{success, data}`` envelope is dropped).
      - failure -> the text is ``"Error: " + json.dumps(data)`` (or ``str(data)``).

    So a test or live harness reading ``call_tool()`` output must parse the success text
    as the data itself (e.g. ``json.loads(text)["artifacts"]``), NOT
    ``["data"]["artifacts"]``; for failures, strip the leading ``"Error: "`` then parse.
    Mistaking the internal envelope for the wire shape is a recurring footgun (it cost a
    ~13-run debugging detour in P6 Slice 1).

    Do NOT change the success shape casually: agents in the wild may already depend on the
    success text being ``data`` rather than the whole envelope. See
    ``docs/CURRENT_ARCHITECTURE.md`` ("Tool Result Surface") and issue #218 (shared parse
    helpers + a contract test that pins this function).
    """
    # For failures, preserve structured dict payloads as JSON instead of
    # stringifying via Python's default `str(dict)` repr.
    _dump_kw: dict[str, Any] = {"separators": (",", ":")} if compact else {"indent": 2}
    if result.get("success"):
        text = json.dumps(result.get("data"), **_dump_kw)
    else:
        _data_val = result.get("data", "Unknown error")
        if isinstance(_data_val, dict):
            text = f"Error: {json.dumps(_data_val, **_dump_kw)}"
        else:
            text = f"Error: {_data_val}"

    return [TextContent(type="text", text=text)]


def _measure_wire_bytes(
    result: dict[str, Any],
    contents: list[TextContent],
    *,
    public_mcp: bool,
) -> int:
    text = contents[0].text if contents else ""
    if not public_mcp:
        return len(text.encode("utf-8"))
    success = bool(result.get("success"))
    envelope = {
        "content": [{"type": "text", "text": text}],
        "structuredContent": {"success": success, "data": result.get("data")},
        "isError": not success,
    }
    return len(json.dumps(envelope, separators=(",", ":"), default=str).encode("utf-8"))


def _project_tool_result(
    result: dict[str, Any], *, public_mcp: bool
) -> list[TextContent] | mcp_types.CallToolResult:
    """Project one owned envelope without changing the legacy text content."""
    max_wire_bytes = _resolve_max_mcp_wire_bytes()
    contents = _format_tool_result(result)
    wire_bytes = _measure_wire_bytes(result, contents, public_mcp=public_mcp)
    if wire_bytes > max_wire_bytes:
        contents = _format_tool_result(result, compact=True)
        wire_bytes = _measure_wire_bytes(result, contents, public_mcp=public_mcp)
    if wire_bytes > max_wire_bytes:

        def compact_wire_bytes(candidate: dict[str, Any]) -> int:
            return _measure_wire_bytes(
                candidate,
                _format_tool_result(candidate, compact=True),
                public_mcp=public_mcp,
            )

        # A refusal must still say what was already changed.
        shortened = shorten_gh_refusal(
            result, lambda candidate: compact_wire_bytes(candidate) <= max_wire_bytes
        )
        if shortened is not None:
            result = shortened
            contents = _format_tool_result(result, compact=True)
            wire_bytes = compact_wire_bytes(result)
    if wire_bytes > max_wire_bytes:
        safe_result: dict[str, Any] = {
            "success": False,
            "data": {
                "errorCode": "payload_too_large",
                "error": "Tool response exceeded the MCP stdio frame safety limit.",
                "payload_bytes": wire_bytes,
                "limit_bytes": max_wire_bytes,
                "nextAction": (
                    "Narrow the request using layer, object_ids, limit/offset pagination, or depth='summary'."
                ),
            },
        }
        safe_contents = _format_tool_result(safe_result, compact=True)
        if not public_mcp:
            return safe_contents
        return mcp_types.CallToolResult(
            content=safe_contents,
            structuredContent={"success": False, "data": safe_result["data"]},
            isError=True,
        )
    if not public_mcp:
        return contents
    success = result["success"]
    return mcp_types.CallToolResult(
        content=contents,
        structuredContent={"success": success, "data": result["data"]},
        isError=not success,
    )


_RHINO_LAUNCH_CANONICAL_TOOL = "rhino_workbench_launch"


def _with_rhino_launch_canonical_tool(result: dict[str, Any]) -> dict[str, Any]:
    out = dict(result)
    data = out.get("data")
    if isinstance(data, dict):
        out["data"] = {**data, "canonicalTool": _RHINO_LAUNCH_CANONICAL_TOOL}
    else:
        out["data"] = {
            "value": data,
            "canonicalTool": _RHINO_LAUNCH_CANONICAL_TOOL,
        }
    return out


META_TOOL_NAMES = MCP_CAPABILITY_GATEWAY_NAMES
_CAPABILITY_INDEX = None
_CAPABILITY_INDEX_STATE: tuple[int, frozenset[str], int, str, bool, bool, bool] | None = None


def _reset_capability_index_cache() -> None:  # test hook
    global _CAPABILITY_INDEX, _CAPABILITY_INDEX_STATE
    _CAPABILITY_INDEX = None
    _CAPABILITY_INDEX_STATE = None


def _scan_dispatch_case_labels() -> frozenset[str]:
    """Names ``call_tool`` can dispatch: ``_call_tool_dispatch`` case labels ∪ meta-tools.

    Scans the dispatch function's own source with ``ast``; ``ast.walk`` recurses into
    ``MatchOr.patterns``, so ``case "a" | "b":`` OR-arms are captured too. Falls back to just
    the meta-tools if the source is unavailable (e.g. a frozen build) rather than raising.
    """
    try:
        src = textwrap.dedent(inspect.getsource(_call_tool_dispatch))
        tree = ast.parse(src)
        labels = {
            node.value.value
            for node in ast.walk(tree)
            if isinstance(node, ast.MatchValue) and isinstance(node.value, ast.Constant)
            and isinstance(node.value.value, str)
        }
        return frozenset(
            name for name in (labels | frozenset(TOOL_HANDLERS.keys()) | frozenset(MCP_BRIDGE_ROUTES.keys()) | META_TOOL_NAMES)
            if resolve_contained_tool(name) is None
        )
    except Exception:
        logger.exception("Could not scan dispatch case labels; capability index limited to meta-tools")
        return META_TOOL_NAMES


# Computed ONCE at import from the real _call_tool_dispatch source, so it is immune to tests that
# monkeypatch _call_tool_dispatch (which would otherwise erase every case label). The dispatch
# surface is static, so a single scan is also cheaper than rescanning on each index build.
_DISPATCHABLE_TOOL_NAMES = _scan_dispatch_case_labels()


def _dispatchable_tool_names() -> frozenset[str]:
    if not TOOL_HANDLERS:
        return _DISPATCHABLE_TOOL_NAMES
    return _DISPATCHABLE_TOOL_NAMES | frozenset(
        name for name in TOOL_HANDLERS if resolve_contained_tool(name) is None
    )


def _collect_agent_records(tools) -> dict:
    """Read-only LM2A link. Fresh catalog from the UNPROFILED surface — no cache, no profile filter.

    Any failure degrades gracefully to an empty mapping so the capability index still builds.
    """
    try:
        from .agent.capability_inventory import build_inventory, collect_live_sources
        from .agent.tool_registry import build_catalog_from_mcp_tools
        catalog = build_catalog_from_mcp_tools(tools)
        inv = build_inventory(collect_live_sources(), catalog)
        return {r.name: r for r in inv.records}
    except Exception:
        logger.exception("LM2A inventory unavailable; capability index will omit agent_record links")
        return {}


async def _get_capability_index():
    global _CAPABILITY_INDEX, _CAPABILITY_INDEX_STATE
    state = (
        registry_revision(),
        frozenset(TOOL_HANDLERS.keys()),
        len(EXTRACTED_SCHEMA_PROVIDERS),
        targeting.effective_target_mode(),
        targeting.is_panel_schema_suppressed(),
        _panel_gh_custody_active(),
        _interactive_command_learning_enabled(),
    )
    if _CAPABILITY_INDEX is None or _CAPABILITY_INDEX_STATE != state:
        tools = await _all_live_tools()
        _CAPABILITY_INDEX = build_index(tools, _collect_agent_records(tools), _dispatchable_tool_names())
        _CAPABILITY_INDEX_STATE = state
    return _CAPABILITY_INDEX


def _coerce_positive_int(value, default):
    """Best-effort positive int for meta-tool numeric args; malformed/non-positive -> default."""
    try:
        n = int(value)
    except (TypeError, ValueError):
        return default
    return n if n > 0 else default


async def _handle_meta_tool(name, arguments, profile, *, _public_mcp=False):
    """Serve the four rook_tools_* progressive-disclosure meta-tools.

    ls/search/read are pure queries over the capability index, readonly-scoped when the active
    profile is READONLY. rook_tools_call re-enters call_tool() for its target with guards in a
    fixed order: recursion -> readonly wall (BEFORE validation) -> mcp_dispatchable ->
    arguments-is-object -> field validation -> dispatch under _dispatch_origin="meta". All caller
    inputs are untrusted (this is a public MCP dispatcher) and coerced/guarded before use.
    """
    if name == "rook_tools_call":
        denial = deny_if_contained(
            arguments.get("name"), DispatchOrigin.PROGRESSIVE_META
        )
        if denial is not None:
            return _project_tool_result({"success": False, "data": denial}, public_mcp=_public_mcp)

    index = await _get_capability_index()
    scope_readonly = (profile == Profile.READONLY)
    if name == "rook_tools_ls":
        return _project_tool_result({"success": True, "data": index.ls(
            str(arguments.get("path") or "/"), _coerce_positive_int(arguments.get("depth"), 1),
            scope_readonly=scope_readonly)}, public_mcp=_public_mcp)
    if name == "rook_tools_search":
        # readonly profile ALWAYS forces safe-only discovery; the readonly_safe arg may only NARROW
        # further (True), never widen a readonly client past the wall.
        want_safe = scope_readonly or bool(arguments.get("readonly_safe"))
        domain = arguments.get("domain")
        return _project_tool_result({"success": True, "data": index.search(
            str(arguments.get("query") or ""), domain=(domain if isinstance(domain, str) else None),
            scope_readonly=want_safe, limit=_coerce_positive_int(arguments.get("limit"), 10))},
            public_mcp=_public_mcp)
    if name == "rook_tools_read":
        rec = index.read(str(arguments.get("name") or ""), scope_readonly=scope_readonly)
        if rec is None:
            return _project_tool_result({"success": False, "data": {"error": "unknown_or_non_dispatchable",
                                                                      "name": arguments.get("name")}},
                                        public_mcp=_public_mcp)
        return _project_tool_result({"success": True, "data": rec}, public_mcp=_public_mcp)
    # rook_tools_call — untrusted input; guards in order: recursion -> readonly wall(target) ->
    # shared_client hidden binding tool -> outer-key check -> mcp_dispatchable ->
    # arguments-is-object -> field validation -> dispatch.
    target = str(arguments.get("name") or "")
    has_arguments_key = "arguments" in arguments
    targs = arguments.get("arguments") if has_arguments_key else {}
    if target in META_TOOL_NAMES:
        return _project_tool_result({"success": False, "data": {"error": "meta_recursion_forbidden",
                                                                  "name": target}},
                                    public_mcp=_public_mcp)
    # The wall runs BEFORE the existence/dispatchability check, by design. Under readonly this is
    # default-deny: an UNKNOWN name (not on the readonly allowlist) returns tool_profile_blocked, not
    # not_mcp_dispatchable (which is what full returns). That is intentional — it keeps rook_tools_call
    # consistent with the scoped discovery above, which hides whether non-safe tools even exist. Moving
    # this below index.read() to "correct" the readonly label would leak that existence (an enumeration
    # oracle for the hidden surface), so keep the wall first.
    if tool_blocked(target, profile):
        return _project_tool_result(profile_blocked_envelope(target, profile), public_mcp=_public_mcp)
    if targeting.is_shared_client_mode() and target in targeting.SHARED_CLIENT_HIDDEN_TOOLS:
        return _project_tool_result(targeting.shared_client_stateless_result(target), public_mcp=_public_mcp)
    extra_outer = sorted(key for key in arguments if key not in {"name", "arguments"})
    if extra_outer:
        return _project_tool_result(
            {
                "success": False,
                "data": {
                    "error": "invalid_arguments",
                    "name": "rook_tools_call",
                    "fields": [
                        f"unexpected outer fields: {', '.join(extra_outer)}; "
                        "nest target arguments (including 'session') inside 'arguments', "
                        'e.g. {"name": "rhino_layers", "arguments": {"session": "rhino-123"}}'
                    ],
                },
            },
            public_mcp=_public_mcp,
        )
    if has_arguments_key and targs is None:
        return _project_tool_result({"success": False, "data": {"error": "invalid_arguments",
                                                                  "name": target,
                                                                  "fields": ["arguments: must be an object"]}},
                                    public_mcp=_public_mcp)
    rec = index.read(target)
    if rec is None:                                                # covers unknown + non-dispatchable
        return _project_tool_result({"success": False, "data": {"error": "not_mcp_dispatchable",
                                                                  "name": target}},
                                    public_mcp=_public_mcp)
    if not isinstance(targs, dict):                                # untrusted arg must not reach dict()
        return _project_tool_result({"success": False, "data": {"error": "invalid_arguments",
                                                                  "name": target,
                                                                  "fields": ["arguments: must be an object"]}},
                                    public_mcp=_public_mcp)
    try:
        validate_public_gh_dispatch(
            target,
            targs,
            panel_locked=_panel_gh_custody_active(),
        )
    except GhDocumentCustodyError as exc:
        return _project_tool_result(
            {
                "success": False,
                "data": {
                    "error": exc.code,
                    "name": target,
                    "fields": [exc.message],
                },
            },
            public_mcp=_public_mcp,
        )
    verrs = validate_arguments(rec["input_schema"], targs)
    if verrs:
        return _project_tool_result({"success": False, "data": {"error": "invalid_arguments",
                                                                  "name": target, "fields": verrs}},
                                    public_mcp=_public_mcp)
    token = _dispatch_origin.set("meta")                           # tag target obs as meta-originated
    try:
        return await call_tool(target, targs, _public_mcp=_public_mcp)  # re-enter full policy path
    finally:
        _dispatch_origin.reset(token)


async def call_tool(
    name: str, arguments: dict[str, Any] | None, *, _public_mcp: bool = False
) -> list[TextContent] | mcp_types.CallToolResult:
    """Handle tool calls with centralized Rhino target routing."""
    denial = deny_if_contained(name, DispatchOrigin.PUBLIC_MCP)
    if denial is not None:
        return _project_tool_result({"success": False, "data": denial}, public_mcp=_public_mcp)
    arguments = dict(arguments) if arguments else {}
    _active_profile = resolve_profile(os.environ)
    if tool_blocked(name, _active_profile):
        return _project_tool_result(profile_blocked_envelope(name, _active_profile),
                                    public_mcp=_public_mcp)

    if targeting.is_shared_client_mode() and name in targeting.SHARED_CLIENT_HIDDEN_TOOLS:
        return _project_tool_result(
            targeting.shared_client_stateless_result(name),
            public_mcp=_public_mcp,
        )

    if name.startswith("rhino_director_"):
        return _project_tool_result({"success": False, "data": f"Unknown tool: {name}"},
                                    public_mcp=_public_mcp)

    if name == "gh_batch_component_info":
        try:
            _validate_gh_batch_component_info_arguments(arguments)
        except ValueError as exc:
            return _project_tool_result(
                {
                    "success": False,
                    "data": {
                        "error": "invalid_arguments",
                        "name": name,
                        "fields": [str(exc)],
                    },
                },
                public_mcp=_public_mcp,
            )

    # Progressive-disclosure meta-tools are intercepted here — AFTER the readonly wall (so a
    # blocked meta-tool is refused like any other) and BEFORE _call_tool_dispatch (so they never
    # hit the universal recording tail themselves). rook_tools_call re-enters call_tool() for its
    # target, so the wall + dispatch + recording all apply to the target unchanged.
    if name in META_TOOL_NAMES:
        return await _handle_meta_tool(name, arguments, _active_profile,
                                       _public_mcp=_public_mcp)

    try:
        arguments, gh_context = prepare_public_gh_dispatch(
            name,
            arguments,
            panel_locked=_panel_gh_custody_active(),
        )
    except GhDocumentCustodyError as exc:
        return _project_tool_result(
            {
                "success": False,
                "data": {
                    "error": exc.code,
                    "name": name,
                    "fields": [exc.message],
                },
            },
            public_mcp=_public_mcp,
        )

    # Authoring preprocessing receives only ordinary tool arguments after the
    # service-owned GH concurrency field has been validated and removed.
    handoff = model_facing_script_handoff(name, arguments)
    if handoff is not None:
        handoff.pop("_is_handoff", None)
        return _project_tool_result(handoff, public_mcp=_public_mcp)
    if name == "gh_canvas_zoom":
        if not any(
            arguments.get(field) is not None for field in ("zoom", "centerX", "centerY")
        ):
            return _project_tool_result(
                {
                    "success": False,
                    "data": {
                        "error": "invalid_arguments",
                        "name": name,
                        "fields": ["Provide at least one of 'zoom', 'centerX', or 'centerY'."],
                    },
                },
                public_mcp=_public_mcp,
            )
    if name == "gh_edit":
        admission = admit_gh_edit_request(arguments)
        if admission is not None:
            return _project_tool_result(admission, public_mcp=_public_mcp)
    if (
        name in _DEPRECATED_INTERACTIVE_COMMAND_TOOLS
        and not _interactive_command_learning_enabled()
    ):
        import time as _time

        _t0 = _time.perf_counter()
        raw_result = _interactive_command_deprecated_result(name)
        get_phase_tracker().record_call(name)
        _record_observation(name, arguments, raw_result, (_time.perf_counter() - _t0) * 1000, None)
        return _project_tool_result(raw_result, public_mcp=_public_mcp)

    eff_policy = targeting.resolve_effective_policy(name, arguments)
    if eff_policy.validation_error is not None:
        return _project_tool_result(
            {"success": False, "data": eff_policy.validation_error},
            public_mcp=_public_mcp,
        )
    policy = eff_policy.policy
    explicit_port = arguments.get("port")
    has_explicit_session = "session" in arguments
    explicit_session = arguments.get("session")

    if targeting.get_panel_target_config_error() is not None and (
        policy.requires_rhino
        or name in {"rhino_launch", "rhino_session_capabilities"}
    ):
        raw_result = {"success": False, "data": targeting.get_panel_target_config_error()}
        if name == "rhino_launch":
            raw_result = _with_rhino_launch_canonical_tool(raw_result)
        return _project_tool_result(raw_result, public_mcp=_public_mcp)

    if (
        name == "rhino_session_capabilities"
        and targeting.get_panel_target_lock() is not None
        and not targeting.panel_session_matches_target_lock(explicit_session)
    ):
        return _project_tool_result(
            targeting.panel_target_locked_result(),
            public_mcp=_public_mcp,
        )

    if targeting.get_panel_target_lock() is not None and name in {"spawn_agent", "plan_and_execute"}:
        return _project_tool_result(
            targeting.panel_target_locked_result(
                message="Background agents are disabled in the embedded panel-locked Claude Code tab."
            ), public_mcp=_public_mcp)

    if name in {"rhino_workbench_launch", "rhino_workbench_list", "rhino_workbench_close"}:
        if targeting.get_panel_target_config_error() is not None:
            return _project_tool_result({"success": False,
                                         "data": targeting.get_panel_target_config_error()},
                                        public_mcp=_public_mcp)
        if targeting.get_panel_target_lock() is not None:
            return _project_tool_result(
                targeting.panel_target_locked_result(
                    message="Workbench lifecycle tools are disabled in the panel-locked Claude Code tab."
                ), public_mcp=_public_mcp)

    if not policy.requires_rhino:
        if has_explicit_session and not targeting.allows_non_routed_session_argument(name):
            return _project_tool_result(targeting.session_not_targetable_result(name),
                                        public_mcp=_public_mcp)
        if name in targeting._SCENE_SESSION_READ_TOOLS:
            scene_route = targeting.resolve_tool_route(
                name,
                explicit_port=explicit_port,
                explicit_session=explicit_session,
                has_explicit_session=has_explicit_session,
                policy_override=targeting.RhinoToolPolicy(True, "read"),
                refuse_ambiguous_read=eff_policy.refuse_ambiguous_read,
            )
            if scene_route.success and scene_route.target is not None:
                dispatch_arguments = dict(arguments)
                if explicit_port is not None:
                    dispatch_arguments["port"] = scene_route.target.port
                dispatch_arguments.pop("session", None)
                with rhino_request_context(
                    port=scene_route.target.port,
                    process_id=scene_route.target.process_id,
                    document_serial_number=scene_route.document_serial_number,
                ):
                    raw_result = await _call_tool_dispatch_with_gh_context(
                        name,
                        dispatch_arguments,
                        context=gh_context,
                        routed_port=scene_route.target.port,
                        verified_instance=scene_route.instance,
                        discovered_instances=scene_route.instances,
                    )
                return _project_tool_result(raw_result, public_mcp=_public_mcp)
            if (
                has_explicit_session
                or explicit_port is not None
                or scene_route.error in {"multiple_rhino_instances", "active_rhino_instance_unavailable"}
            ):
                return _project_tool_result(targeting.route_error_result(scene_route), public_mcp=_public_mcp)
        raw_result = await _call_tool_dispatch_with_gh_context(
            name,
            arguments,
            context=gh_context,
        )
        return _project_tool_result(raw_result, public_mcp=_public_mcp)

    route = targeting.resolve_tool_route(
        name,
        explicit_port=explicit_port,
        explicit_session=explicit_session,
        has_explicit_session=has_explicit_session,
        policy_override=policy,
        refuse_ambiguous_read=eff_policy.refuse_ambiguous_read,
    )
    if eff_policy.allow_rhino9_absent_fallback:
        unselected = (not has_explicit_session and explicit_port is None and targeting.get_panel_target_lock() is None)
        if not route.success:
            if route.error == "no_rhino_instance" and unselected:
                offline_args = dict(arguments)
                offline_args["_rhino9_fallback_reason"] = "rhino9_not_running"
                raw_result = await _call_tool_dispatch_with_gh_context(
                    name,
                    offline_args,
                    context=gh_context,
                )
                return _project_tool_result(raw_result, public_mcp=_public_mcp)
            return _project_tool_result(targeting.route_error_result(route), public_mcp=_public_mcp)
        if route.selection in {"auto", "active"} and unselected:
            inst_list = [i for i in (route.instances or ([route.instance] if route.instance else [])) if isinstance(i, dict)]
            if inst_list and all(isinstance(i.get("rhinoMajorVersion"), int) and i["rhinoMajorVersion"] < 9 for i in inst_list):
                offline_args = dict(arguments)
                offline_args["_rhino9_fallback_reason"] = "rhino9_unavailable_only_rhino8"
                raw_result = await _call_tool_dispatch_with_gh_context(
                    name,
                    offline_args,
                    context=gh_context,
                )
                return _project_tool_result(raw_result, public_mcp=_public_mcp)
    orig_speckle_custody: dict[str, Any] = {}
    if name == "speckle_publish":
        if "session" in arguments:
            orig_speckle_custody["_original_session"] = arguments.get("session")
        if "document_serial_number" in arguments:
            orig_speckle_custody["_original_document_serial_number"] = arguments.get("document_serial_number")
        if "expected_host_generation_id" in arguments:
            orig_speckle_custody["_original_expected_host_generation_id"] = arguments.get(
                "expected_host_generation_id"
            )

    if not route.success:
        if name == "speckle_publish" and (
            route.error
            in {
                "no_rhino_instance",
                "rhino_session_not_found",
                "active_rhino_instance_unavailable",
            }
            or (route.error == "target_unavailable" and targeting.get_panel_target_lock() is not None)
        ):
            from .speckle.publish import has_recoverable_operation

            if has_recoverable_operation(arguments):
                offline_args = dict(arguments)
                doc_applied = targeting.apply_locked_document_context(offline_args)
                if isinstance(doc_applied, dict) and doc_applied.get("success") is False:
                    return _project_tool_result(doc_applied, public_mcp=_public_mcp)
                offline_args = doc_applied
                offline_args.update(orig_speckle_custody)
                panel_lock = targeting.get_panel_target_lock()
                if panel_lock is not None:
                    offline_args["_routed_session"] = f"rhino-{panel_lock.process_id}"
                offline_args["_offline_replay_mode"] = True
                offline_args.pop("session", None)
                raw_result = await _call_tool_dispatch_with_gh_context(
                    name,
                    offline_args,
                    context=gh_context,
                )
                return _project_tool_result(raw_result, public_mcp=_public_mcp)
        return _project_tool_result(targeting.route_error_result(route), public_mcp=_public_mcp)
    if route.target is None:
        return _project_tool_result(
            {
                "success": False,
                "data": {
                    "error": "rhino_target_unavailable",
                    "instances": route.instances or [],
                },
            },
            public_mcp=_public_mcp,
        )

    dispatch_arguments = dict(arguments)
    doc_applied = targeting.apply_locked_document_context(dispatch_arguments)
    if isinstance(doc_applied, dict) and doc_applied.get("success") is False:
        return _project_tool_result(doc_applied, public_mcp=_public_mcp)
    dispatch_arguments = doc_applied
    if orig_speckle_custody:
        dispatch_arguments.update(orig_speckle_custody)
    if name == "speckle_publish":
        dispatch_arguments["_routed_session"] = f"rhino-{route.target.process_id}"
    if explicit_port is not None:
        dispatch_arguments["port"] = route.target.port
    dispatch_arguments.pop("session", None)

    with rhino_request_context(
        port=route.target.port,
        process_id=route.target.process_id,
        document_serial_number=route.document_serial_number,
    ):
        raw_result = await _call_tool_dispatch_with_gh_context(
            name,
            dispatch_arguments,
            context=gh_context,
            routed_port=route.target.port,
            verified_instance=route.instance,
            discovered_instances=route.instances,
        )
    raw_result = targeting.attach_route_metadata(raw_result, route)
    return _project_tool_result(raw_result, public_mcp=_public_mcp)


@mcp.call_tool()
async def _mcp_call_tool(name: str, arguments: dict[str, Any]):
    return await call_tool(name, arguments, _public_mcp=True)


def _install_mcp_call_tool_containment_wrapper() -> None:
    """Project closed refusals that must precede MCP schema validation."""
    retained_handler = mcp.request_handlers[mcp_types.CallToolRequest]
    if getattr(retained_handler, "_rook_containment_wrapper", False):
        return

    async def containment_handler(request):
        raw_name = request.params.name
        raw_arguments = request.params.arguments
        if resolve_contained_tool(raw_name) is not None:
            result = await call_tool(raw_name, None, _public_mcp=True)
            return mcp_types.ServerResult(result)

        if isinstance(raw_arguments, Mapping):
            try:
                validate_public_gh_dispatch(
                    raw_name,
                    raw_arguments,
                    panel_locked=_panel_gh_custody_active(),
                )
            except GhDocumentCustodyError:
                result = await call_tool(
                    raw_name,
                    dict(raw_arguments),
                    _public_mcp=True,
                )
                return mcp_types.ServerResult(result)

        if raw_name == "rook_tools_call":
            outer = raw_arguments
            target = outer.get("name") if isinstance(outer, Mapping) else None
            active_profile = resolve_profile(os.environ)
            if (
                resolve_contained_tool(target) is not None
                or (isinstance(target, str) and tool_blocked(target, active_profile))
                or (
                    isinstance(target, str)
                    and targeting.is_shared_client_mode()
                    and target in targeting.SHARED_CLIENT_HIDDEN_TOOLS
                )
                or (
                    isinstance(outer, Mapping)
                    and (
                        any(key not in {"name", "arguments"} for key in outer)
                        or ("arguments" in outer and outer["arguments"] is None)
                    )
                )
            ):
                result = await call_tool(
                    raw_name,
                    dict(outer) if isinstance(outer, Mapping) else None,
                    _public_mcp=True,
                )
                return mcp_types.ServerResult(result)

        return await retained_handler(request)

    containment_handler._rook_containment_wrapper = True
    containment_handler._rook_retained_handler = retained_handler
    mcp.request_handlers[mcp_types.CallToolRequest] = containment_handler


_install_mcp_call_tool_containment_wrapper()


def _validate_profile_or_exit() -> None:
    """Fail fast at startup if ROOK_MCP_TOOL_PROFILE is invalid."""
    import sys

    try:
        resolve_profile(os.environ)
    except InvalidProfileError as exc:
        sys.stderr.write(f"FATAL: {exc}\n")
        raise SystemExit(2)


def main():
    """Run the MCP server."""
    _validate_profile_or_exit()
    import asyncio
    import sys

    # Prevent stale .pyc bytecode caches from masking source edits
    sys.dont_write_bytecode = True

    # Windows: the stdio reader must never leave a ReadFile pending on the stdin pipe,
    # or the first lazy import of a BLAS-bearing extension deadlocks in LoadLibrary.
    from .win_stdio import install_polling_stdin

    install_polling_stdin()

    async def run():
        async with stdio_server() as (read_stream, write_stream):
            await mcp.run(read_stream, write_stream, mcp.create_initialization_options())

    asyncio.run(run())


if __name__ == "__main__":
    main()
