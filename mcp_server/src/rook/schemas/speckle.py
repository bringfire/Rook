"""Speckle Phase 1, 2A & 2B-2a MCP tool schemas."""

from __future__ import annotations

from mcp.types import Tool

PHASE1_SPECKLE_TOOL_NAMES: frozenset[str] = frozenset(
    {
        "speckle_accounts",
        "speckle_projects",
        "speckle_models",
        "speckle_versions",
        "speckle_query",
        "speckle_diff",
        "speckle_status",
        "speckle_lineage",
    }
)

PHASE2A_SPECKLE_TOOL_NAMES: frozenset[str] = PHASE1_SPECKLE_TOOL_NAMES | frozenset(
    {
        "speckle_session_inspect",
        "speckle_pull_context",
    }
)

PHASE2B2A_SPECKLE_TOOL_NAMES: frozenset[str] = PHASE2A_SPECKLE_TOOL_NAMES | frozenset(
    {
        "speckle_publish",
    }
)

_ACCOUNT_SELECTOR_PROPS = {
    "server": {
        "type": "string",
        "description": "Optional Speckle server URL or origin (e.g. https://app.speckle.systems).",
    },
    "account_id": {
        "type": "string",
        "description": "Optional Speckle user ID to disambiguate multiple accounts on one origin.",
    },
    "user_email": {
        "type": "string",
        "description": "Optional Speckle account email to disambiguate multiple accounts.",
    },
}

_FILTER_ITEM_SCHEMA = {
    "type": "object",
    "properties": {
        "field": {"type": "string"},
        "op": {
            "type": "string",
            "enum": [
                "eq",
                "neq",
                "in",
                "contains",
                "lt",
                "lte",
                "gt",
                "gte",
                "between",
                "bbox_intersects",
            ],
        },
        "value": {},
        "min": {"type": "array", "items": {"type": "number"}, "minItems": 3, "maxItems": 3},
        "max": {"type": "array", "items": {"type": "number"}, "minItems": 3, "maxItems": 3},
    },
    "required": ["op"],
    "additionalProperties": False,
}

SPECKLE_TOOLS: tuple[Tool, ...] = (
    Tool(
        name="speckle_accounts",
        description=(
            "List available Speckle accounts and servers (respecting RookChat panel_locked "
            "credential isolation), returning canonical origins and user metadata without raw tokens."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "include_warnings": {
                    "type": "boolean",
                    "default": True,
                    "description": "Include non-fatal account store diagnostic warnings.",
                },
                "probe_env": {
                    "type": "boolean",
                    "default": True,
                    "description": (
                        "Probe activeUser online to resolve userId and principalKey for env-token "
                        "accounts (set false for offline-only account inspection)."
                    ),
                },
            },
            "additionalProperties": False,
        },
    ),
    Tool(
        name="speckle_projects",
        description="Search or list Speckle projects accessible to the active principal.",
        inputSchema={
            "type": "object",
            "properties": {
                **_ACCOUNT_SELECTOR_PROPS,
                "query": {"type": "string", "description": "Optional project name search text."},
                "limit": {"type": "integer", "minimum": 1, "maximum": 100, "default": 25},
            },
            "additionalProperties": False,
        },
    ),
    Tool(
        name="speckle_models",
        description="List models/branches in a Speckle project with immutable modelIds and head versions.",
        inputSchema={
            "type": "object",
            "properties": {
                **_ACCOUNT_SELECTOR_PROPS,
                "project_id": {"type": "string", "minLength": 1},
                "prefix": {"type": "string", "description": "Optional model name prefix (e.g. 'rook/')."},
                "limit": {"type": "integer", "minimum": 1, "maximum": 100, "default": 50},
            },
            "required": ["project_id"],
            "additionalProperties": False,
        },
    ),
    Tool(
        name="speckle_versions",
        description=(
            "List version history for a Speckle model, classifying each version as "
            "parquet_v4 or graphql_legacy."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                **_ACCOUNT_SELECTOR_PROPS,
                "project_id": {"type": "string", "minLength": 1},
                "model_id": {"type": "string", "minLength": 1},
                "limit": {"type": "integer", "minimum": 1, "maximum": 100, "default": 25},
            },
            "required": ["project_id", "model_id"],
            "additionalProperties": False,
        },
    ),
    Tool(
        name="speckle_query",
        description=(
            "Query objects, EAV properties, typed relations, or envelope nodes in a Speckle version "
            "using bounded structured filters (supports IN_COLLECTION `layer`, `layerPath`, `container` filtering on objects; no arbitrary SQL)."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                **_ACCOUNT_SELECTOR_PROPS,
                "project_id": {"type": "string", "minLength": 1},
                "model_id": {"type": "string", "minLength": 1},
                "version_id": {"type": "string", "minLength": 1},
                "dataset": {
                    "type": "string",
                    "enum": ["objects", "properties", "relations", "nodes"],
                    "default": "objects",
                },
                "filters": {"type": "array", "items": _FILTER_ITEM_SCHEMA},
                "columns": {"type": "array", "items": {"type": "string"}},
                "limit": {"type": "integer", "minimum": 1, "maximum": 500, "default": 100},
                "offline_only": {
                    "type": "boolean",
                    "default": False,
                    "description": "Query only locally cached bundle data for the active principal.",
                },
                "require_online_auth": {
                    "type": "boolean",
                    "default": False,
                    "description": "Fail closed if online project authorization cannot be verified.",
                },
            },
            "required": ["project_id", "model_id", "version_id"],
            "additionalProperties": False,
        },
    ),
    Tool(
        name="speckle_diff",
        description=(
            "Semantically compare two Speckle versions by applicationId, flagging missing/duplicate IDs "
            "and computing property deltas and unit-normalized centroid displacements."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                **_ACCOUNT_SELECTOR_PROPS,
                "project_id": {"type": "string", "minLength": 1},
                "base_model_id": {"type": "string", "minLength": 1},
                "base_version_id": {"type": "string", "minLength": 1},
                "target_version_id": {"type": "string", "minLength": 1},
                "target_model_id": {"type": "string"},
                "allow_cross_model": {"type": "boolean", "default": False},
                "filters": {"type": "array", "items": _FILTER_ITEM_SCHEMA},
                "units": {
                    "type": "string",
                    "description": "Fallback length unit (e.g. m, mm, ft) if not present on version rows.",
                },
                "limit": {
                    "type": "integer",
                    "minimum": 1,
                    "maximum": 5000,
                    "default": 2000,
                    "description": "Maximum elements compared per version (default 2000, max 5000).",
                },
            },
            "required": ["project_id", "base_model_id", "base_version_id", "target_version_id"],
            "additionalProperties": False,
        },
    ),
    Tool(
        name="speckle_status",
        description=(
            "Report strictly read-only offline Speckle readiness for the active principal "
            "(accounts, DuckDB/Parquet support, cache partition, revocation status, and staging registry summary)."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                **_ACCOUNT_SELECTOR_PROPS,
                "require_online_auth": {"type": "boolean", "default": False},
            },
            "additionalProperties": False,
        },
    ),
    Tool(
        name="speckle_lineage",
        description=(
            "Strictly read-only host-independent inspection of GraphRoots-vocabulary provenance sidecars "
            "and remote rook-op:<operationId> commit status."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                **_ACCOUNT_SELECTOR_PROPS,
                "project_id": {"type": "string", "minLength": 1},
                "model_id": {"type": "string", "minLength": 1},
                "operation_id": {
                    "type": "string",
                    "pattern": "^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$",
                    "description": "Unique caller-supplied operation ID matching ^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$.",
                },
                "online": {"type": "boolean", "default": True},
                "require_online_auth": {"type": "boolean", "default": False},
            },
            "required": ["project_id", "model_id", "operation_id"],
            "additionalProperties": False,
        },
    ),
    Tool(
        name="speckle_session_inspect",
        description=(
            "Strictly read-only inspection of the live pinned Rhino/Grasshopper document custody, "
            "_SpeckleRef slices, unfinished sync journals, and optional staleness."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                **_ACCOUNT_SELECTOR_PROPS,
                "session": {"type": "string", "minLength": 1},
                "expected_host_generation_id": {"type": "string", "minLength": 1},
                "document_serial_number": {"type": "integer", "minimum": 1},
                "expected_gh_document_id": {"type": "string", "minLength": 1},
                "include_gh": {"type": "boolean", "default": True},
                "check_staleness": {"type": "boolean", "default": False},
                "offline_only": {"type": "boolean", "default": False},
                "require_online_auth": {"type": "boolean", "default": False},
            },
            "additionalProperties": False,
        },
    ),
    Tool(
        name="speckle_pull_context",
        description=(
            "Pull a bounded, validated Speckle reference slice into a pinned Rhino document "
            "(supports mode='rhino_ref' with detail='lightweight' and detail='full' native .3dm / SGEO MESH materialization, "
            "atomic create-with-tags, IN_COLLECTION layer/layerPath filtering, and two-generation crash recovery)."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                **_ACCOUNT_SELECTOR_PROPS,
                "session": {"type": "string", "minLength": 1},
                "project_id": {"type": "string", "minLength": 1},
                "model_id": {"type": "string", "minLength": 1},
                "version_id": {"type": "string", "minLength": 1},
                "slice_id": {"type": "string", "minLength": 1, "default": "default"},
                "mode": {
                    "type": "string",
                    "enum": ["rhino_ref", "gh_node"],
                    "default": "rhino_ref",
                },
                "detail": {
                    "type": "string",
                    "enum": ["lightweight", "full"],
                    "default": "lightweight",
                },
                "filters": {"type": "array", "items": _FILTER_ITEM_SCHEMA},
                "limit": {"type": "integer", "minimum": 1, "maximum": 500, "default": 500},
                "lock_layer": {"type": "boolean", "default": True},
                "use_axis_boxes": {"type": "boolean", "default": False},
                "expected_host_generation_id": {"type": "string", "minLength": 1},
                "document_serial_number": {"type": "integer", "minimum": 1},
                "offline_only": {"type": "boolean", "default": False},
                "require_online_auth": {"type": "boolean", "default": False},
            },
            "required": ["project_id", "model_id", "version_id"],
            "additionalProperties": False,
        },
    ),
    Tool(
        name="speckle_publish",
        description=(
            "Publish active Rhino selection or explicit object IDs cleanly as a .3dm snapshot "
            "to an operator-registered `rook/*` Speckle staging model with presigned upload security, "
            "pre-PUT freshness checks, crash-recoverable operation ledgers, and GH2 GraphRoots provenance backlinking."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                **_ACCOUNT_SELECTOR_PROPS,
                "session": {"type": "string", "minLength": 1},
                "project_id": {"type": "string", "minLength": 1},
                "model_id": {"type": "string", "minLength": 1},
                "operation_id": {
                    "type": "string",
                    "pattern": "^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$",
                    "description": "Unique caller-supplied operation ID matching ^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$.",
                },
                "source": {
                    "type": "string",
                    "enum": ["rhino", "gh"],
                    "default": "rhino",
                },
                "ids": {
                    "type": "array",
                    "items": {"type": "string", "minLength": 1},
                    "minItems": 1,
                },
                "exclude_references": {
                    "type": "boolean",
                    "description": "Defaults to true for active selection, false when explicit ids are passed.",
                },
                "message": {"type": "string"},
                "expected_head_version_id": {"type": "string", "minLength": 1},
                "wait_timeout_seconds": {
                    "type": "number",
                    "minimum": 1.0,
                    "maximum": 40.0,
                    "default": 35.0,
                },
                "expected_host_generation_id": {"type": "string", "minLength": 1},
                "document_serial_number": {"type": "integer", "minimum": 1},
            },
            "required": ["project_id", "model_id", "operation_id"],
            "additionalProperties": False,
        },
    ),
)
