"""Grasshopper document-scope classification for public MCP dispatch."""

from __future__ import annotations

import copy
import json
import uuid
from contextlib import contextmanager
from contextvars import ContextVar
from dataclasses import dataclass
from enum import Enum
from typing import Any, Callable, Iterator, Mapping

EXPECTED_GH_DOCUMENT_ID_ARGUMENT = "expectedGhDocumentId"
INTERNAL_GH_SCOPE_FIELD = "_rookGhDispatchScope"
INTERNAL_EXPECTED_GH_DOCUMENT_ID_FIELD = "_rookExpectedGhDocumentId"

_EXPECTED_GH_DOCUMENT_ID_SCHEMA = {
    "type": "string",
    "description": (
        "Canonical Grasshopper DocumentID observed immediately before this mutation."
    ),
}


class GhToolClassification(str, Enum):
    DOCUMENT_INDEPENDENT = "document_independent"
    OBSERVATION = "observation"
    MUTATION = "mutation"
    TRANSITION = "transition"


_DOCUMENT_INDEPENDENT_GH_TOOLS = frozenset(
    {
        "gh_add_pattern",
        "gh_categories",
        "gh_component_search",
        "gh_consolidate",
        "gh_constraints",
        "gh_end_exploration",
        "gh_knowledge_query",
        "gh_knowledge_reload",
        "gh_library",
        "gh_migration_status",
        "gh_pattern_links",
        "gh_pattern_stats",
        "gh_query_observations",
        "gh_query_patterns",
        "gh_record_investigation",
        "gh_record_learning",
        "gh_record_pattern_use",
        "gh_reflect",
        "gh_save_pattern",
        "gh_save_recipe",
        "gh_session_current",
        "gh_session_end",
        "gh_session_history",
        "gh_session_note",
        "gh_start_exploration",
        "gh_structure_query",
        "gh_validate_latency",
        "gh_validate_regression",
        "gh_validate_scenarios",
    }
)

_GH_OBSERVATION_TOOLS = frozenset(
    {
        "gh_batch_component_info",
        "gh_canvas_image",
        "gh_errors",
        "gh_extract_recipe",
        "gh_get_reference",
        "gh_inspect_output",
        "gh_learn_canvas",
        "gh_selection",
        "gh_snapshot",
        "gh_solve_readiness",
        "gh_status",
        "gh_upgrade_recipe",
        "gh_wait_for_solve_readiness",
    }
)

_GH_MUTATION_TOOLS = frozenset(
    {
        "chirp_create",
        "gh_align",
        "gh_bake_output",
        "gh_canvas_cleanup",
        "gh_canvas_focus",
        "gh_canvas_zoom",
        "gh_clear",
        "gh_clear_reference",
        "gh_cluster",
        "gh_connect",
        "gh_create_csharp_script",
        "gh_create_python_script",
        "gh_create_script",
        "gh_distribute",
        "gh_edit",
        "gh_explore_component",
        "gh_explore_deep",
        "gh_investigate",
        "gh_move",
        "gh_preview",
        "gh_set_reference",
        "gh_set_script",
        "gh_set_script_pins",
        "gh_set_value",
        "gh_straighten_wires",
        "gh_undo",
        "gh_update_script",
    }
)

_GH_TRANSITION_TOOLS = frozenset(
    {
        "gh_document_open",
        "gh_document_new",
        "gh_learn_directory",
    }
)

_GH_TOOL_CLASSIFICATIONS = {
    **{
        name: GhToolClassification.DOCUMENT_INDEPENDENT
        for name in _DOCUMENT_INDEPENDENT_GH_TOOLS
    },
    **{name: GhToolClassification.OBSERVATION for name in _GH_OBSERVATION_TOOLS},
    **{name: GhToolClassification.MUTATION for name in _GH_MUTATION_TOOLS},
    **{name: GhToolClassification.TRANSITION for name in _GH_TRANSITION_TOOLS},
}


@dataclass(frozen=True)
class GhDispatchContext:
    classification: GhToolClassification
    expected_gh_document_id: str | None


class GhDocumentCustodyError(ValueError):
    def __init__(self, code: str, message: str):
        super().__init__(message)
        self.code = code
        self.message = message


_CURRENT_GH_DISPATCH: ContextVar[GhDispatchContext | None] = ContextVar(
    "_CURRENT_GH_DISPATCH", default=None
)
_CURRENT_GH_DOCUMENT_ID: ContextVar[str | None] = ContextVar(
    "_CURRENT_GH_DOCUMENT_ID", default=None
)
_CURRENT_GH_CUSTODY_ERROR: ContextVar[str | None] = ContextVar(
    "_CURRENT_GH_CUSTODY_ERROR", default=None
)
# The writes sent in the current mutation scope, in order.
_CURRENT_GH_WRITES: ContextVar[list[dict[str, Any]] | None] = ContextVar(
    "_CURRENT_GH_WRITES", default=None
)

GH_CUSTODY_ERRORS = frozenset({"gh_target_changed", "gh_target_unavailable"})
_MAX_REPORTED_GH_WRITES = 50

# POST routes that read, solve or move the view. Every other POST is a write.
_GH_POST_ROUTES_WITHOUT_CHANGES = frozenset(
    {
        "/gh/batch-component-info",
        "/gh/canvas/focus",
        "/gh/canvas/zoom",
        "/gh/library",
        "/gh/snapshot",
        "/gh/solve",
        "/gh/wait-for-solve-readiness",
    }
)
# Routes whose success always means a change.
_GH_ROUTES_THAT_ALWAYS_CHANGE = frozenset(
    {
        "/gh/cluster",
        "/gh/connect",
        "/gh/create-component",
        "/gh/create-panel",
        "/gh/create-slider",
        "/gh/group-resize",
        "/gh/script-params",
        "/gh/set-reference",
        "/gh/undo",
    }
)
# Routes that report how many objects they changed.
_GH_ROUTE_CHANGE_COUNTS = {
    "/gh/clear": ("objectsRemoved",),
    "/gh/move": ("moved",),
    "/gh/preview": ("modified",),
    "/gh/bake": ("totalAdded", "totalReplaced", "totalRemoved"),
    "/gh/edit": ("created", "deleted", "values_set", "connected", "disconnected"),
}


def is_canonical_gh_document_id(value: Any) -> bool:
    """Return whether ``value`` is a lowercase D-format UUID other than zero."""
    if not isinstance(value, str):
        return False
    try:
        parsed = uuid.UUID(value)
    except ValueError:
        return False
    return parsed.int != 0 and value == str(parsed)


def classify_gh_tool(name: str) -> GhToolClassification | None:
    """Classify one public Grasshopper tool, or return ``None`` for other tools."""
    return _GH_TOOL_CLASSIFICATIONS.get(name)


def augment_gh_input_schema(
    name: str,
    schema: Mapping[str, Any],
    *,
    panel_locked: bool = False,
) -> dict[str, Any]:
    """Project the reserved concurrency field into guarded mutation schemas."""
    projected = copy.deepcopy(dict(schema))
    if (
        not panel_locked
        or classify_gh_tool(name) is not GhToolClassification.MUTATION
    ):
        return projected

    properties = dict(projected.get("properties") or {})
    properties[EXPECTED_GH_DOCUMENT_ID_ARGUMENT] = dict(
        _EXPECTED_GH_DOCUMENT_ID_SCHEMA
    )
    projected["properties"] = properties
    required = list(projected.get("required") or [])
    if EXPECTED_GH_DOCUMENT_ID_ARGUMENT not in required:
        required.append(EXPECTED_GH_DOCUMENT_ID_ARGUMENT)
    projected["required"] = required
    return projected


def validate_public_gh_dispatch(
    name: str,
    arguments: Mapping[str, Any],
    *,
    panel_locked: bool = False,
) -> GhDispatchContext | None:
    """Validate public GH custody arguments without changing the caller mapping."""
    if not panel_locked:
        return None
    classification = classify_gh_tool(name)
    if classification is None:
        return None

    forbidden = sorted(
        key
        for key in arguments
        if key in {
            INTERNAL_GH_SCOPE_FIELD,
            INTERNAL_EXPECTED_GH_DOCUMENT_ID_FIELD,
        }
    )
    if forbidden:
        raise GhDocumentCustodyError(
            "invalid_arguments",
            f"service-owned fields are not accepted: {', '.join(forbidden)}",
        )

    raw_expected = arguments.get(EXPECTED_GH_DOCUMENT_ID_ARGUMENT)
    if classification is not GhToolClassification.MUTATION:
        if EXPECTED_GH_DOCUMENT_ID_ARGUMENT in arguments:
            raise GhDocumentCustodyError(
                "invalid_arguments",
                f"{EXPECTED_GH_DOCUMENT_ID_ARGUMENT} is not accepted for {name}",
            )
        return GhDispatchContext(classification, None)

    if EXPECTED_GH_DOCUMENT_ID_ARGUMENT not in arguments:
        raise GhDocumentCustodyError(
            "gh_target_required",
            f"{EXPECTED_GH_DOCUMENT_ID_ARGUMENT} is required for {name}",
        )
    if not isinstance(raw_expected, str):
        raise GhDocumentCustodyError(
            "invalid_arguments",
            f"{EXPECTED_GH_DOCUMENT_ID_ARGUMENT} must be a canonical GUID string",
        )
    try:
        parsed = uuid.UUID(raw_expected)
    except (AttributeError, ValueError):
        raise GhDocumentCustodyError(
            "invalid_arguments",
            f"{EXPECTED_GH_DOCUMENT_ID_ARGUMENT} must be a canonical GUID string",
        ) from None
    canonical = str(parsed)
    if parsed.int == 0 or raw_expected != canonical:
        raise GhDocumentCustodyError(
            "invalid_arguments",
            f"{EXPECTED_GH_DOCUMENT_ID_ARGUMENT} must use lowercase D format",
        )
    return GhDispatchContext(classification, canonical)


def prepare_public_gh_dispatch(
    name: str,
    arguments: Mapping[str, Any],
    *,
    panel_locked: bool = False,
) -> tuple[dict[str, Any], GhDispatchContext | None]:
    """Separate the reserved public field from ordinary tool arguments."""
    prepared = dict(arguments)
    context = validate_public_gh_dispatch(
        name,
        prepared,
        panel_locked=panel_locked,
    )
    if context is None:
        return prepared, None
    prepared.pop(EXPECTED_GH_DOCUMENT_ID_ARGUMENT, None)
    return prepared, context


def current_gh_dispatch_context() -> GhDispatchContext | None:
    return _CURRENT_GH_DISPATCH.get()


@contextmanager
def gh_dispatch_scope(context: GhDispatchContext | None) -> Iterator[None]:
    token = _CURRENT_GH_DISPATCH.set(context)
    document_token = _CURRENT_GH_DOCUMENT_ID.set(None)
    error_token = _CURRENT_GH_CUSTODY_ERROR.set(None)
    writes_token = _CURRENT_GH_WRITES.set([])
    try:
        yield
    finally:
        _CURRENT_GH_WRITES.reset(writes_token)
        _CURRENT_GH_CUSTODY_ERROR.reset(error_token)
        _CURRENT_GH_DOCUMENT_ID.reset(document_token)
        _CURRENT_GH_DISPATCH.reset(token)


def _gh_custody_failure(error: str) -> dict[str, Any]:
    messages = {
        "gh_target_changed": "The active Grasshopper document changed before dispatch.",
        "gh_target_unavailable": (
            "The Grasshopper operation did not return an authenticated "
            "document identity."
        ),
    }
    return {
        "success": False,
        "data": {"error": error, "message": messages[error]},
    }


def _latch_gh_custody_error(error: str) -> None:
    """Record a refusal, but never replace a known document change."""
    if _CURRENT_GH_CUSTODY_ERROR.get() != "gh_target_changed":
        _CURRENT_GH_CUSTODY_ERROR.set(error)


def refuse_changed_gh_document() -> dict[str, Any]:
    """Refuse this dispatch because its document was replaced meanwhile."""
    _latch_gh_custody_error("gh_target_changed")
    return _gh_custody_failure("gh_target_changed")


def _is_gh_custody_error(error: Any) -> bool:
    # Other tools may report a dict or a list here.
    return isinstance(error, str) and error in GH_CUSTODY_ERRORS


def _gh_write_outcome(
    endpoint: str, payload: Mapping[str, Any], reply: Any, document_id: str | None
) -> str:
    """Return ``changed``, ``unchanged`` or ``unknown`` for one answered write."""
    if not isinstance(reply, Mapping):
        return "unknown"
    success = reply.get("success") is True
    data = reply.get("data")
    if not isinstance(data, Mapping):
        nothing_to_undo = endpoint == "/gh/undo" and data == "Nothing to undo"
        return "unchanged" if nothing_to_undo and not success else "unknown"
    if success and data.get("ghDocumentId") != document_id:
        return "unknown"
    if not success and _is_gh_custody_error(data.get("error")):
        return "unchanged"  # The companion checks the document before it acts.

    if "solve_relevant_mutation_committed" in data:
        committed = data["solve_relevant_mutation_committed"]
        if type(committed) is not bool:
            return "unknown"
        return "changed" if committed else "unchanged"

    names = _GH_ROUTE_CHANGE_COUNTS.get(endpoint)
    if names is not None:
        source = data.get("edit_summary") if endpoint == "/gh/edit" else data
        if not isinstance(source, Mapping):
            return "unknown"
        counts = [source.get(name) for name in names]
        if any(type(count) is int and count > 0 for count in counts):
            return "changed"
        if not success or any(type(count) is not int for count in counts):
            return "unknown"
        if endpoint == "/gh/edit" and (source.get("errors") or payload.get("groups")):
            return "unknown"  # Group changes and failed operations are not counted.
        if endpoint == "/gh/bake":
            return "unknown"  # The reply does not say whether a layer was added.
        return "unchanged"

    if endpoint == "/gh/clear-reference":
        # The usual reply is the same whether or not there was anything to clear.
        nothing_to_clear = data.get("message") == "No persistent data to clear"
        return "unchanged" if success and nothing_to_clear else "unknown"

    if success and endpoint in _GH_ROUTES_THAT_ALWAYS_CHANGE:
        return "changed"
    return "unknown"


def begin_gh_write(
    endpoint: str, method: str, payload: Mapping[str, Any] | None
) -> dict[str, Any] | None:
    """Record a write before it is sent, or return ``None`` for other requests."""
    context = current_gh_dispatch_context()
    writes = _CURRENT_GH_WRITES.get()
    payload = payload or {}
    if (
        context is None
        or context.classification is not GhToolClassification.MUTATION
        or writes is None
        or not endpoint.startswith("/gh/")
        or method.upper() == "GET"
        or endpoint in _GH_POST_ROUTES_WITHOUT_CHANGES
        or (endpoint == "/gh/script" and payload.get("script") is None)
    ):
        return None
    write = {
        "endpoint": endpoint,
        "payload": payload,
        "outcome": "unknown",  # Until a reply shows more.
        "guid": None,
    }
    writes.append(write)
    return write


def finish_gh_write(write: dict[str, Any], reply: Any) -> None:
    """Record what the companion's reply says about a sent write."""
    context = current_gh_dispatch_context()
    write["outcome"] = _gh_write_outcome(
        write["endpoint"],
        write["payload"],
        reply,
        context.expected_gh_document_id if context is not None else None,
    )
    data = reply.get("data") if isinstance(reply, Mapping) else None
    guid = data.get("guid") if isinstance(data, Mapping) else None
    if isinstance(guid, str):
        write["guid"] = guid


def _reported_gh_write(write: Mapping[str, Any]) -> dict[str, Any]:
    reported = {
        "operation": write["endpoint"].removeprefix("/gh/"),
        "outcome": write["outcome"],
    }
    if write["guid"] is not None:
        reported["guid"] = write["guid"]
    return reported


def _gh_mutation_custody_failure(
    error: str, result: dict[str, Any], document_id: str | None
) -> dict[str, Any]:
    """Refuse a mutation without hiding what it did before its document changed.

    The outcome comes from the writes that were sent, not from the tool's result,
    because each tool reports its work differently.
    """
    failure = _gh_custody_failure(error)
    data = failure["data"]
    writes = _CURRENT_GH_WRITES.get() or []
    tool_data = result.get("data")
    refused_itself = isinstance(tool_data, Mapping) and tool_data.get("error") == error
    if error == "gh_target_changed" and not refused_itself:
        data["message"] = (
            "The active Grasshopper document changed during this operation."
        )

    outcomes = {write["outcome"] for write in writes}
    if not outcomes - {"unchanged"}:
        # The result may hold what the tool read, so it is not passed on.
        data["change_status"] = "unchanged"
        data["message"] += " Nothing was changed."
        return failure

    if any(write["endpoint"] == "/gh/bake" for write in writes):
        target = "the Rhino document"
        check = "Check the Rhino document with rhino_objects"
    else:
        target = f"Grasshopper document {document_id}"
        check = "Make that document active again and take a fresh gh_snapshot"
    if "changed" in outcomes:
        data["change_status"] = "changed"
        data["message"] += (
            f" The operation had already changed {target}. Do not repeat what"
            f" writes and tool_result report as done. {check} before you continue."
        )
    else:
        data["change_status"] = "unknown"
        data["message"] += (
            f" The operation may have changed {target}."
            f" {check} before you repeat anything."
        )
    data["writes"] = [
        _reported_gh_write(write) for write in writes[:_MAX_REPORTED_GH_WRITES]
    ]
    if len(writes) > _MAX_REPORTED_GH_WRITES:
        data["writes_omitted"] = len(writes) - _MAX_REPORTED_GH_WRITES
    data["tool_result"] = result
    return failure


def shorten_gh_refusal(
    result: Mapping[str, Any], fits: Callable[[dict[str, Any]], bool]
) -> dict[str, Any] | None:
    """Leave the largest parts out of a refusal's ``tool_result`` until it fits."""
    data = result.get("data")
    if (
        not isinstance(data, Mapping)
        or not _is_gh_custody_error(data.get("error"))
        or "change_status" not in data
        or not isinstance(data.get("tool_result"), Mapping)
    ):
        return None
    tool_result = dict(data["tool_result"])
    tool_data = tool_result.get("data")
    parts = dict(tool_data) if isinstance(tool_data, Mapping) else {}
    by_size = sorted(
        parts, key=lambda key: len(json.dumps(parts[key], default=str)), reverse=True
    )
    omitted: list[str] = []

    def shortened(**changes: Any) -> dict[str, Any]:
        kept = {key: value for key, value in data.items() if key != "tool_result"}
        return {
            **result,
            "data": {
                **kept,
                "message": (
                    f"{data['message']} The answer was too large, so these parts of"
                    f" tool_result were left out: {', '.join(omitted)}."
                ),
                **changes,
                "tool_result_omitted": list(omitted),
            },
        }

    for key in by_size:
        del parts[key]
        omitted.append(str(key))
        candidate = shortened(tool_result={**tool_result, "data": dict(parts)})
        if fits(candidate):
            return candidate
    omitted[:] = ["all"]
    candidate = shortened()
    return candidate if fits(candidate) else None


def observe_gh_document_id(result: Mapping[str, Any]) -> dict[str, Any]:
    """Latch and reconcile managed document identity for this dispatch scope."""
    projected = dict(result)
    context = current_gh_dispatch_context()
    if context is None:
        return projected

    if result.get("success") is not True:
        data = result.get("data")
        error = data.get("error") if isinstance(data, Mapping) else None
        if (
            context.classification is not GhToolClassification.TRANSITION
            and _is_gh_custody_error(error)
        ):
            _latch_gh_custody_error(error)
        return projected
    if context.classification is GhToolClassification.DOCUMENT_INDEPENDENT:
        return projected

    data = result.get("data")
    if not isinstance(data, Mapping):
        _latch_gh_custody_error("gh_target_unavailable")
        return _gh_custody_failure("gh_target_unavailable")
    raw = data.get("ghDocumentId")
    if not isinstance(raw, str):
        _latch_gh_custody_error("gh_target_unavailable")
        return _gh_custody_failure("gh_target_unavailable")
    try:
        parsed = uuid.UUID(raw)
    except ValueError:
        _latch_gh_custody_error("gh_target_unavailable")
        return _gh_custody_failure("gh_target_unavailable")
    if parsed.int == 0 or raw != str(parsed):
        _latch_gh_custody_error("gh_target_unavailable")
        return _gh_custody_failure("gh_target_unavailable")

    observed = _CURRENT_GH_DOCUMENT_ID.get()
    expected = context.expected_gh_document_id
    if (
        context.classification is GhToolClassification.OBSERVATION
        and observed is not None
    ):
        expected = observed

    if expected is not None and raw != expected:
        return refuse_changed_gh_document()

    if context.classification is GhToolClassification.TRANSITION or observed is None:
        _CURRENT_GH_DOCUMENT_ID.set(raw)
    return projected


def clear_observed_gh_document_id() -> None:
    """Require a later managed call to establish a fresh document identity."""
    _CURRENT_GH_DOCUMENT_ID.set(None)


def project_current_gh_document_id(
    result: Mapping[str, Any], context: GhDispatchContext | None
) -> dict[str, Any]:
    """Project the final observed identity onto one document-scoped result."""
    projected = dict(result)
    if (
        context is None
        or context.classification is GhToolClassification.DOCUMENT_INDEPENDENT
    ):
        return projected
    custody_error = _CURRENT_GH_CUSTODY_ERROR.get()
    if custody_error is not None:
        if context.classification is GhToolClassification.MUTATION:
            return _gh_mutation_custody_failure(
                custody_error, projected, context.expected_gh_document_id
            )
        return _gh_custody_failure(custody_error)
    if projected.get("success") is not True:
        return projected
    document_id = _CURRENT_GH_DOCUMENT_ID.get()
    data = projected.get("data")
    if document_id is None or not isinstance(data, Mapping):
        return {
            "success": False,
            "data": {
                "error": "gh_target_unavailable",
                "message": (
                    "The Grasshopper operation did not return an authenticated "
                    "document identity."
                ),
            },
        }
    projected_data = dict(data)
    projected_data["ghDocumentId"] = document_id
    projected["data"] = projected_data
    return projected


def apply_gh_dispatch_to_http_data(
    endpoint: str, data: Mapping[str, Any] | None
) -> dict[str, Any] | None:
    """Attach the current service-owned GH context to one GH bridge request."""
    context = current_gh_dispatch_context()
    if context is None or not endpoint.startswith("/gh/"):
        return dict(data) if data is not None else None

    projected = dict(data) if data is not None else {}
    projected[INTERNAL_GH_SCOPE_FIELD] = context.classification.value
    expected = context.expected_gh_document_id
    if context.classification is GhToolClassification.OBSERVATION:
        expected = _CURRENT_GH_DOCUMENT_ID.get() or expected
    if expected is not None:
        projected[INTERNAL_EXPECTED_GH_DOCUMENT_ID_FIELD] = expected
    return projected
