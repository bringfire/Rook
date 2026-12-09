"""RookCAD (AutoCAD / Rhino.Inside.AutoCAD bridge) MCP tool schemas."""

from __future__ import annotations

from mcp.types import Tool

from ._common import _rookbim_empty_input_schema


ROOKCAD_TOOLS: tuple[Tool, ...] = (
    Tool(
        name="rookcad_status",
        description=(
            "Return health, host runtime matrix, open DWG summary, active command, "
            "and modal-dialog watchdog state for the RookCAD Rhino.Inside.AutoCAD bridge. "
            "Read-only on the host."
        ),
        inputSchema=_rookbim_empty_input_schema(),
    ),
    Tool(
        name="rookcad_active_document",
        description=(
            "Return active AutoCAD drawing identity and summary metadata from the "
            "RookCAD bridge. Read-only on the host."
        ),
        inputSchema=_rookbim_empty_input_schema(),
    ),
    Tool(
        name="rookcad_xrefs",
        description=(
            "Inspect the AutoCAD external-reference (Xref) graph for the active or specified "
            "drawing (path, pathType, attach/overlay, status, nesting parents/children, and "
            "host-space insertion transforms). Read-only on the host."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "documentKey": {"type": "string", "description": "Optional open drawing documentKey from rookcad_status."},
                "includeGhosts": {"type": "boolean", "description": "Include ghost/unresolved xref nodes when traversing the graph."},
                "includeInsertions": {"type": "boolean", "description": "Include per-xref host-space BlockReference insertion transforms (default true)."},
                "limit": {"type": "integer", "description": "Maximum xref nodes to return per page (1..2000, default 200)."},
                "offset": {"type": "integer", "description": "Zero-based pagination offset (default 0)."},
                "maxInsertionsPerXref": {"type": "integer", "description": "Maximum insertion records returned per xref node (1..2000, default 200)."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": [],
            "additionalProperties": False,
        },
    ),
    Tool(
        name="rookcad_query_entities",
        description=(
            "Query AutoCAD entities by type, layer glob, space (model_space, paper_space, block), "
            "and XData app/key, recursively traversing resolved xrefs with combined host-space "
            "bounds and stable identity envelopes (sourceDwgPath, handle, hostXrefName, hostXrefHandle). "
            "Read-only on the host."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "documentKey": {"type": "string", "description": "Optional open drawing documentKey from rookcad_status."},
                "types": {"type": "array", "items": {"type": "string"}, "description": "Entity type names or aliases (e.g. text, dbtext, mtext, polyline, lwpolyline, block, insert, hatch, line)."},
                "layers": {"type": "array", "items": {"type": "string"}, "description": "Layer name patterns supporting * and ? globs (matched against both raw xref|layer and leaf layer)."},
                "spaces": {"type": "array", "items": {"type": "string"}, "description": "Spaces to search: model_space, paper_space, paper_space:<layout>, block, block:<name>, or all. Defaults to ['model_space']."},
                "includeXrefs": {"type": "boolean", "description": "Recursively traverse resolved xref insertions (default true)."},
                "xrefNames": {"type": "array", "items": {"type": "string"}, "description": "Optional xref name/chain glob filters when includeXrefs is true."},
                "xdataApp": {"type": "string", "description": "Optional RegApp name filter for XData."},
                "xdataKey": {"type": "string", "description": "Optional substring filter across XData values."},
                "includeXdata": {"type": "boolean", "description": "Include decoded XData records on returned entities (default false unless xdata filters are set)."},
                "includeGeometrySummary": {"type": "boolean", "description": "Include bounds, text, length, area, patternName, blockName, and attributes (default true)."},
                "limit": {"type": "integer", "description": "Maximum entities to return per page (1..2000, default 200)."},
                "offset": {"type": "integer", "description": "Zero-based pagination offset (default 0)."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": [],
            "additionalProperties": False,
        },
    ),
    Tool(
        name="rookcad_entity_info",
        description=(
            "Fetch full metadata, geometry summary, bounds, attributes, and XData for one AutoCAD "
            "entity by hexadecimal handle (and optional hostXrefName / hostXrefHandle when nested inside an xref). "
            "Read-only on the host."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "handle": {"type": "string", "description": "Hexadecimal AutoCAD entity handle (e.g. '1A4F')."},
                "documentKey": {"type": "string", "description": "Optional open drawing documentKey from rookcad_status."},
                "hostXrefName": {"type": "string", "description": "Optional host xref block name or '>' chain when querying an entity inside an xref."},
                "hostXrefHandle": {"type": "string", "description": "Optional hexadecimal handle (or '>' handle chain such as '10>20' for nested xrefs) of the host BlockReference xref insertion."},
                "space": {"type": "string", "description": "Optional space selector (e.g. 'model_space', 'paper_space:<layout>', or 'block:<name>') to disambiguate lookups."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["handle"],
            "additionalProperties": False,
        },
    ),
    Tool(
        name="rookcad_capture",
        description=(
            "Capture the active AutoCAD document view to a PNG file via DocumentExtension.CapturePreviewImage. "
            "Does not switch layouts or modify the drawing. Read-only on the host."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "documentKey": {"type": "string", "description": "Optional open drawing documentKey from rookcad_status."},
                "width": {"type": "integer", "description": "Image width in pixels (64..3840, default 1280)."},
                "height": {"type": "integer", "description": "Image height in pixels (64..2160, default 720)."},
                "layout": {"type": "string", "description": "Optional expected active layout name; fails with 409 layout_not_active if another tab is active."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": [],
            "additionalProperties": False,
        },
    ),
    Tool(
        name="rookcad_select_entities",
        description=(
            "Sync the AutoCAD interactive selection set to specific host entity handles (and optionally zoom). "
            "Requires AutoCAD to be idle and updates UI selection state only (no database geometry/layer writes)."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "handles": {"type": "array", "items": {"type": "string"}, "description": "Non-empty list of hexadecimal host entity handles to select."},
                "documentKey": {"type": "string", "description": "Optional open drawing documentKey from rookcad_status."},
                "zoom": {"type": "boolean", "description": "Zoom the active viewport to the selected entities' combined extents (default false)."},
                "paddingFactor": {"type": "number", "description": "Viewport zoom padding multiplier (1.0..3.0, default 1.15)."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["handles"],
            "additionalProperties": False,
        },
    ),
    Tool(
        name="rookcad_clear_selection",
        description=(
            "Clear AutoCAD's active implied UI selection without modifying database geometry."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "documentKey": {"type": "string", "description": "Optional open drawing documentKey from rookcad_status."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": [],
            "additionalProperties": False,
        },
    ),
    Tool(
        name="rookcad_zoom",
        description=(
            "Zoom AutoCAD's active viewport to extents, specific entity handles, or an explicit 3D bounding box. "
            "Updates UI view state only without modifying database entities."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "documentKey": {"type": "string", "description": "Optional open drawing documentKey from rookcad_status."},
                "mode": {"type": "string", "enum": ["extents", "entities", "bounds"], "description": "Zoom target mode (default 'extents')."},
                "handles": {"type": "array", "items": {"type": "string"}, "description": "Hexadecimal host handles (required when mode='entities')."},
                "min": {"type": "array", "items": {"type": "number"}, "description": "3-element [x, y, z] minimum corner (required when mode='bounds')."},
                "max": {"type": "array", "items": {"type": "number"}, "description": "3-element [x, y, z] maximum corner (required when mode='bounds')."},
                "paddingFactor": {"type": "number", "description": "Viewport zoom padding multiplier (1.0..3.0, default 1.15)."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": [],
            "additionalProperties": False,
        },
    ),
    Tool(
        name="rookcad_dwg_health",
        description=(
            "Read-only DWG health check inspecting file header/code-page versions, isolated Audit report findings, "
            "fonts (SHX/BigFont/TTF), proxy entities/objects, and xref resolution. Pass filePath for isolated disk snapshot "
            "inspection (runs Audit in an isolated temp directory) or omit/pass documentKey for open editor inspection."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "filePath": {"type": "string", "description": "Existing regular .dwg file path on disk (mutually exclusive with documentKey)."},
                "documentKey": {"type": "string", "description": "Open drawing documentKey from rookcad_status (skips Audit to avoid .adt collision)."},
                "includeAudit": {"type": "boolean", "description": "Run isolated Audit check when mode='file' (default true)."},
                "includeFonts": {"type": "boolean", "description": "Inspect TextStyle SHX/BigFont/TTF resolution (default true)."},
                "includeProxies": {"type": "boolean", "description": "Inspect ProxyEntity/ProxyObject instances (default true)."},
                "includeXrefs": {"type": "boolean", "description": "Inspect external reference resolution (default true)."},
                "allowLossyCodePageConversion": {"type": "boolean", "description": "Allow opening legacy pre-2007 DWGs when exact Windows code page NLS tables are missing (default false)."},
                "maxAuditLines": {"type": "integer", "minimum": 1, "maximum": 500, "description": "Maximum audit finding lines to return (1..500, default 100)."},
                "maxFonts": {"type": "integer", "minimum": 1, "maximum": 500, "description": "Maximum font issues to return (1..500, default 100)."},
                "maxProxies": {"type": "integer", "minimum": 1, "maximum": 500, "description": "Maximum proxy groups to return (1..500, default 100)."},
                "maxXrefs": {"type": "integer", "minimum": 1, "maximum": 500, "description": "Maximum unresolved xrefs to return (1..500, default 100)."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": [],
            "additionalProperties": False,
        },
    ),
    Tool(
        name="rookcad_operation_receipt",
        description=(
            "Read-only lookup of mutating CAD operation receipts (recover-dwg / manage-xref) retained in the active AutoCAD session. "
            "Never enqueues work onto the AutoCAD UI thread. Use when a mutating call timed out or returned an indeterminate status."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "operationId": {"type": "string", "maxLength": 64, "pattern": "^[A-Za-z0-9._-]+$", "description": "Optional operationId (max 64 chars [A-Za-z0-9._-]). Omit to list recent retained receipts."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": [],
            "additionalProperties": False,
        },
    ),
    Tool(
        name="rookcad_recover_dwg",
        description=(
            "Headless isolated DWG recovery & audit repair with version preservation, staged verification before publication, "
            "atomic file replacement with optional backup, and optional post-commit xref reload. Requires ROOK_CAD_ALLOW_HOST_WRITES=1."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "filePath": {"type": "string", "description": "Existing source .dwg file path on local/mapped disk."},
                "outputPath": {"type": "string", "description": "Output .dwg path (mutually exclusive with inPlace=true)."},
                "inPlace": {"type": "boolean", "description": "Recover source file in place with backup option (default false; mutually exclusive with outputPath)."},
                "overwrite": {"type": "boolean", "description": "Allow replacing existing outputPath (default false)."},
                "createBackup": {"type": "boolean", "description": "Keep .rook_bak_<timestamp>_<uid8>.dwg backup when replacing an existing file (default true)."},
                "targetVersion": {"type": "string", "enum": ["preserve", "ac1014", "ac1015", "ac1018", "ac1021", "ac1024", "ac1027", "ac1032"], "description": "Output DWG version (default 'preserve')."},
                "allowLossyCodePageConversion": {"type": "boolean", "description": "Allow opening legacy DWGs when host code page NLS tables are missing (default false)."},
                "reloadReferencingXrefs": {"type": "boolean", "description": "Best-effort reload of active open host xrefs pointing to the recovered file (default false)."},
                "skipUnloadedXrefs": {"type": "boolean", "description": "Preserve unloaded xref states during post-commit reload (default true)."},
                "verifyAfterWrite": {"type": "boolean", "description": "Re-open and audit staged output in an isolated verify folder before publication (default true)."},
                "maxAuditLines": {"type": "integer", "minimum": 1, "maximum": 500, "description": "Maximum fix audit lines to return (1..500, default 100)."},
                "operationId": {"type": "string", "maxLength": 64, "pattern": "^[A-Za-z0-9._-]+$", "description": "Optional client idempotency key (max 64 chars [A-Za-z0-9._-])."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["filePath"],
            "additionalProperties": False,
        },
    ),
    Tool(
        name="rookcad_manage_xref",
        description=(
            "Manage top-level external references in the active AutoCAD document inside a single atomic transaction "
            "(reload, unload, detach, repath, or attach). Does not save the host drawing to disk. Requires ROOK_CAD_ALLOW_HOST_WRITES=1."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "action": {"type": "string", "enum": ["reload", "unload", "repath", "attach", "detach"], "description": "Xref mutation action to perform."},
                "documentKey": {"type": "string", "description": "Optional open drawing documentKey; must match the active drawing."},
                "xrefNames": {"type": "array", "items": {"type": "string", "minLength": 1}, "minItems": 1, "maxItems": 100, "description": "Top-level xref names (required for detach/reload/unload unless all=true; 1 item or 'name' for repath)."},
                "all": {"type": "boolean", "description": "Apply to all top-level xrefs (allowed only for reload/unload, default false)."},
                "name": {"type": "string", "description": "Target xref name (for repath) or explicit block name (optional for attach)."},
                "filePath": {"type": "string", "description": "Target .dwg file path on local/mapped disk (required for attach/repath)."},
                "xrefType": {"type": "string", "enum": ["overlay", "attach"], "description": "Reference type for attach (default 'overlay')."},
                "pathType": {"type": "string", "enum": ["relative", "full"], "description": "Stored path mode for attach/repath (default 'relative')."},
                "reloadAfterRepath": {"type": "boolean", "description": "Reload and verify identity before commit on repath (default true)."},
                "space": {"type": "string", "enum": ["model_space", "paper_space"], "description": "Insertion space for attach (default 'model_space')."},
                "layer": {"type": "string", "description": "Existing host layer name for attached BlockReference."},
                "insertionPoint": {"type": "array", "items": {"type": "number"}, "minItems": 3, "maxItems": 3, "description": "3-element [x, y, z] insertion point for attach (default [0,0,0])."},
                "scale": {"type": "array", "items": {"type": "number"}, "minItems": 3, "maxItems": 3, "description": "3-element [sx, sy, sz] non-zero scale factors for attach (default [1,1,1])."},
                "rotationDeg": {"type": "number", "description": "Rotation in degrees for attach (default 0.0)."},
                "operationId": {"type": "string", "maxLength": 64, "pattern": "^[A-Za-z0-9._-]+$", "description": "Optional client idempotency key (max 64 chars [A-Za-z0-9._-])."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["action"],
            "additionalProperties": False,
        },
    ),
)
