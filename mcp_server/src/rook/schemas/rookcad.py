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
    Tool(
        name="rookcad_write_dwg",
        description=(
            "Export selected Rhino ModelSpace layers/objects from the active/bound Rhino document into one or more clean AutoCAD .dwg files "
            "via isolated staged databases, mandatory audit verification, atomic publication, and optional xref reload. Requires ROOK_CAD_ALLOW_HOST_WRITES=1."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "outputPath": {"type": "string", "description": "Single destination .dwg file path (mutually exclusive with outputDir, parentLayers, fileNameTemplate)."},
                "outputDir": {"type": "string", "description": "Existing local/mapped destination directory for per-root-layer .dwg export (mutually exclusive with outputPath, layers)."},
                "parentLayers": {"type": "array", "items": {"type": "string", "minLength": 1}, "minItems": 1, "maxItems": 200, "uniqueItems": True, "description": "Non-overlapping Rhino root/parent layers (only with outputDir)."},
                "layers": {"type": "array", "items": {"type": "string", "minLength": 1}, "minItems": 1, "maxItems": 500, "uniqueItems": True, "description": "Rhino layer full paths/names to export (only with outputPath)."},
                "objectIds": {"type": "array", "items": {"type": "string", "minLength": 1}, "minItems": 1, "maxItems": 5000, "uniqueItems": True, "description": "Explicit Rhino object GUIDs to export."},
                "includeSublayers": {"type": "boolean", "description": "Include descendant layers under selected layers/parentLayers (default true)."},
                "includeHidden": {"type": "boolean", "description": "Include hidden Rhino objects/layers (default false)."},
                "includeLocked": {"type": "boolean", "description": "Include locked Rhino objects/layers (default true)."},
                "fileNameTemplate": {"type": "string", "description": "Output filename template containing {parentLayer} and ending with .dwg (only with outputDir, default '{parentLayer}.dwg')."},
                "overwrite": {"type": "boolean", "description": "Allow replacing existing baseline DWG targets (default false)."},
                "createBackup": {"type": "boolean", "description": "Keep .rook_bak_<timestamp>_<uid8>.dwg backup when replacing an existing file (default true)."},
                "targetVersion": {"type": "string", "enum": ["ac1018", "ac1021", "ac1024", "ac1027", "ac1032"], "description": "Target AutoCAD DWG format version (default 'ac1032')."},
                "allowLossyCodePageConversion": {"type": "boolean", "description": "Allow lossy legacy ANSI conversion if non-representable characters exist on ac1018 (default false)."},
                "targetUnits": {"type": "string", "enum": ["millimeters", "centimeters", "meters", "inches", "feet"], "description": "Target AutoCAD INSUNITS/MEASUREMENT when scaling Rhino geometry (required for Custom/unmapped Rhino units)."},
                "templatePath": {"type": "string", "description": "Optional existing local/mapped .dwt or .dwg template file."},
                "onUnsupportedGeometry": {"type": "string", "enum": ["skip_and_report", "fail"], "description": "How unsupported geometry types (Brep, Mesh, Extrusion, Light, etc.) are handled (default 'skip_and_report')."},
                "verifyAfterWrite": {"type": "boolean", "description": "Mandatory isolated reopen + header + audit verification before publication (default true; false rejected)."},
                "reloadReferencingXrefs": {"type": "boolean", "description": "Best-effort reload of active open host xrefs pointing to written file(s) (default false)."},
                "skipUnloadedXrefs": {"type": "boolean", "description": "Preserve unloaded xref states during post-commit reload (default true)."},
                "maxUnsupportedItems": {"type": "integer", "minimum": 1, "maximum": 500, "description": "Maximum unsupportedGeometry entries to return inline (default 100)."},
                "maxAuditLines": {"type": "integer", "minimum": 1, "maximum": 500, "description": "Maximum verification audit lines to parse (1..500, default 100)."},
                "mappingProfile": {
                    "type": "object",
                    "description": "Optional inline JSON layer/linetype/text/hatch/xdata/draworder profile.",
                    "properties": {
                        "layerNamePolicy": {"type": "string", "enum": ["flatten_dash", "strip_parent_root", "leaf"]},
                        "layerOverrides": {
                            "type": "object",
                            "additionalProperties": {
                                "type": "object",
                                "properties": {
                                    "colorAci": {"type": "integer", "minimum": 1, "maximum": 255},
                                    "colorRgb": {"type": "array", "items": {"type": "integer", "minimum": 0, "maximum": 255}, "minItems": 3, "maxItems": 3},
                                    "lineweightMm": {"type": "number"},
                                    "transparencyPercent": {"type": "integer", "minimum": 0, "maximum": 90},
                                    "linetype": {"type": "string", "minLength": 1},
                                    "isPlottable": {"type": "boolean"},
                                },
                                "additionalProperties": False,
                            },
                        },
                        "textStyleMap": {
                            "type": "object",
                            "additionalProperties": {
                                "type": "object",
                                "properties": {
                                    "styleName": {"type": "string", "minLength": 1},
                                    "fontFile": {"type": "string", "minLength": 1},
                                    "typeFace": {"type": "string", "minLength": 1},
                                    "widthFactor": {"type": "number"},
                                },
                                "additionalProperties": False,
                            },
                        },
                        "hatchPolicy": {
                            "type": "object",
                            "properties": {
                                "associative": {"type": "boolean"},
                                "boundaryReferenceKey": {"type": "string", "minLength": 1},
                                "boundaryLayer": {"type": "string", "minLength": 1},
                                "defaultPattern": {"type": "string", "minLength": 1},
                                "patternScale": {"type": "number"},
                                "patternAngleDeg": {"type": "number"},
                            },
                            "additionalProperties": False,
                        },
                        "xdataPolicy": {
                            "type": "object",
                            "properties": {
                                "enabled": {"type": "boolean"},
                                "regAppName": {"type": "string", "minLength": 1},
                                "includeUserText": {"type": "boolean"},
                                "stampProvenance": {"type": "boolean"},
                                "onOversizedValue": {"type": "string", "enum": ["truncate_and_warn", "fail"]},
                            },
                            "additionalProperties": False,
                        },
                        "drawOrder": {
                            "type": "object",
                            "properties": {
                                "enabled": {"type": "boolean"},
                                "layerOrder": {"type": "array", "items": {"type": "string", "minLength": 1}},
                                "entityKindOrder": {"type": "array", "items": {"type": "string", "enum": ["hatch", "curve", "block", "text", "point"]}},
                            },
                            "additionalProperties": False,
                        },
                    },
                    "additionalProperties": False,
                },
                "operationId": {"type": "string", "maxLength": 64, "pattern": "^[A-Za-z0-9._-]+$", "description": "Optional client idempotency key (max 64 chars [A-Za-z0-9._-])."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "additionalProperties": False,
        },
    ),
    Tool(
        name="rookcad_edit_dwg",
        description=(
            "Atomically edit an existing .dwg file (in-place or copy) via declarative hex-handle operations "
            "(set_layer, set_text, set_xdata, move_vertex, set_attribute, transform, erase) in one staged transaction "
            "with pre-commit associative hatch validation and mandatory verifyAfterWrite gate. Requires ROOK_CAD_ALLOW_HOST_WRITES=1."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "filePath": {"type": "string", "description": "Existing local/mapped source .dwg file path."},
                "inPlace": {"type": "boolean", "description": "Edit filePath in place (default true when outputPath omitted; mutually exclusive with outputPath)."},
                "outputPath": {"type": "string", "description": "Optional copy-mode destination .dwg path (mutually exclusive with inPlace=true)."},
                "overwrite": {"type": "boolean", "description": "Allow replacing existing outputPath in copy mode (default false)."},
                "createBackup": {"type": "boolean", "description": "Keep .rook_bak_<timestamp>_<uid8>.dwg backup when replacing an existing file (default true)."},
                "targetVersion": {"type": "string", "enum": ["preserve", "ac1014", "ac1015", "ac1018", "ac1021", "ac1024", "ac1027", "ac1032"], "description": "Output DWG version (default 'preserve')."},
                "allowLossyCodePageConversion": {"type": "boolean", "description": "Allow lossy legacy ANSI conversion when retained/edited strings contain non-representable characters (default false)."},
                "createLayerIfMissing": {"type": "boolean", "description": "Default permission for set_layer to create missing layers (default false)."},
                "verifyAfterWrite": {"type": "boolean", "description": "Mandatory isolated reopen + header + audit verification before publication (default true; false rejected)."},
                "reloadReferencingXrefs": {"type": "boolean", "description": "Best-effort reload of active open host xrefs (defaults true for in-place, false for copy mode)."},
                "skipUnloadedXrefs": {"type": "boolean", "description": "Preserve unloaded xref states during post-commit reload (default true)."},
                "maxAuditLines": {"type": "integer", "minimum": 1, "maximum": 500, "description": "Maximum verification audit lines to parse (1..500, default 100)."},
                "operationId": {"type": "string", "maxLength": 64, "pattern": "^[A-Za-z0-9._-]+$", "description": "Optional client idempotency key (max 64 chars [A-Za-z0-9._-])."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
                "operations": {
                    "type": "array",
                    "minItems": 1,
                    "maxItems": 500,
                    "description": "Ordered sequence of 1..500 entity edits executed inside one atomic transaction.",
                    "items": {
                        "type": "object",
                        "properties": {
                            "op": {"type": "string", "enum": ["set_layer", "set_text", "set_xdata", "move_vertex", "set_attribute", "transform", "erase"]},
                            "handle": {"type": "string", "minLength": 1, "description": "Hexadecimal layout entity handle (e.g. '1A4' or '0x1A4')."},
                            "layer": {"type": "string", "minLength": 1},
                            "createLayerIfMissing": {"type": "boolean"},
                            "text": {"type": "string"},
                            "textStyle": {"type": "string", "minLength": 1},
                            "height": {"type": "number"},
                            "regAppName": {"type": "string", "minLength": 1},
                            "values": {"type": "object", "additionalProperties": {"type": "string"}},
                            "remove": {"type": "boolean"},
                            "vertexIndex": {"type": "integer", "minimum": 0},
                            "position": {"type": "array", "items": {"type": "number"}, "minItems": 2, "maxItems": 3},
                            "delta": {"type": "array", "items": {"type": "number"}, "minItems": 2, "maxItems": 3},
                            "tag": {"type": "string", "minLength": 1},
                            "value": {"type": "string"},
                            "translation": {"type": "array", "items": {"type": "number"}, "minItems": 3, "maxItems": 3},
                            "rotationDeg": {"type": "number"},
                            "rotationOrigin": {"type": "array", "items": {"type": "number"}, "minItems": 3, "maxItems": 3},
                            "scale": {"type": "number"},
                            "scaleOrigin": {"type": "array", "items": {"type": "number"}, "minItems": 3, "maxItems": 3},
                        },
                        "required": ["op", "handle"],
                        "additionalProperties": False,
                    },
                },
            },
            "required": ["filePath", "operations"],
            "additionalProperties": False,
        },
    ),
    Tool(
        name="rookcad_import_to_rhino",
        description=(
            "Import geometry, layers, blocks, hatches, annotations, and ROOKCAD XData provenance from an "
            "AutoCAD DWG/xref scene into either the live Rhino document (two-phase journaled transaction) or "
            "a standalone .3dm + .sidecar.json verified bundle."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "filePath": {"type": "string", "description": "Local source .dwg path (mutually exclusive with documentKey)."},
                "documentKey": {"type": "string", "description": "Open AutoCAD drawing documentKey from /cad/status (mutually exclusive with filePath)."},
                "documentSerialNumber": {"type": "integer", "minimum": 1, "description": "Optional live Rhino document serial number to bind before dispatch."},
                "outputPath": {"type": "string", "description": "Optional standalone destination .3dm path (when omitted, imports into active live Rhino document)."},
                "sidecarPath": {"type": "string", "description": "Optional rookcad.sidecar.v1 .json path."},
                "overwrite": {"type": "boolean", "description": "Allow replacing existing outputPath / sidecarPath (default false)."},
                "sourceUnits": {"type": "string", "description": "Explicit source unit override (required when DWG INSUNITS is Unitless; supports millimeters..miles and us_survey_feet/inch/yard/mile)."},
                "targetUnits": {"type": "string", "description": "Optional target length unit for standalone .3dm (millimeters, centimeters, meters, inches, feet, ...)."},
                "spaces": {
                    "type": "array",
                    "items": {"type": "string", "enum": ["model_space", "paper_space", "all_layouts"]},
                    "description": "CAD spaces to import (default ['model_space']).",
                },
                "includeXrefs": {"type": "boolean", "description": "Traverse attached xrefs and top-level overlays safely without FindFile (default true)."},
                "entityTypes": {"type": "array", "items": {"type": "string"}, "description": "Optional CAD entity type filter."},
                "layers": {"type": "array", "items": {"type": "string"}, "description": "Optional CAD layer glob filter (MatchesGlob)."},
                "xdataApp": {"type": "string", "description": "Optional RegApp filter (default ROOKCAD)."},
                "xdataKey": {"type": "string", "description": "Optional XData key filter within xdataApp."},
                "layerPolicy": {"type": "string", "enum": ["prefix_root", "preserve"], "description": "Target Rhino layer hierarchy policy (default 'prefix_root')."},
                "targetRootLayer": {"type": "string", "description": "Root Rhino layer name for 'prefix_root' (default 'RookCad')."},
                "onExisting": {"type": "string", "enum": ["replace_by_identity", "skip", "duplicate"], "description": "Collision policy for live Rhino re-import (default 'replace_by_identity')."},
                "explodeBlocks": {"type": "boolean", "description": "Expand block inserts inline instead of preserving InstanceDefinitions (default false)."},
                "includeInvisibleAttributes": {"type": "boolean", "description": "Include invisible BlockReference attributes (default false)."},
                "excludeGeneratedHatchBoundaries": {"type": "boolean", "description": "Skip Slice 4A generated/legacy hatch boundary curves (default true)."},
                "onUnsupportedGeometry": {"type": "string", "enum": ["skip_and_report", "fail"], "description": "Behavior when encountering unsupported CAD entity types (default 'skip_and_report')."},
                "operationId": {"type": "string", "maxLength": 64, "pattern": "^[A-Za-z0-9._-]+$", "description": "Optional client idempotency key (max 64 chars [A-Za-z0-9._-])."},
                "maxUnsupportedItems": {"type": "integer", "minimum": 0, "maximum": 1000, "description": "Maximum unsupported geometry items in response (0..1000, default 100)."},
                "maxReturnedItems": {"type": "integer", "minimum": 0, "maximum": 1000, "description": "Maximum imported record summaries in response (0..1000, default 200)."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "additionalProperties": False,
        },
    ),
    Tool(
        name="rookcad_diff",
        description=(
            "Read-only structural diff between selected live Rhino geometry and a CAD DWG/open drawing "
            "(with symmetric split-hatch consolidation, provenance/handle/user_key matching, unit conversion, "
            "area/text/position tolerances, ownership manifest rules, and incomplete-scope safety guards)."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "documentSerialNumber": {"type": "integer", "minimum": 1, "description": "Optional live Rhino document serial number."},
                "rhino": {
                    "type": "object",
                    "properties": {
                        "parentLayers": {"type": "array", "items": {"type": "string"}},
                        "layers": {"type": "array", "items": {"type": "string"}},
                        "objectIds": {"type": "array", "items": {"type": "string"}},
                        "includeSublayers": {"type": "boolean"},
                        "includeHidden": {"type": "boolean"},
                        "includeLocked": {"type": "boolean"},
                    },
                    "additionalProperties": False,
                },
                "cad": {
                    "type": "object",
                    "properties": {
                        "filePath": {"type": "string"},
                        "documentKey": {"type": "string"},
                        "spaces": {"type": "array", "items": {"type": "string", "enum": ["model_space", "paper_space", "all_layouts"]}},
                        "includeXrefs": {"type": "boolean"},
                        "layers": {"type": "array", "items": {"type": "string"}},
                        "entityTypes": {"type": "array", "items": {"type": "string"}},
                        "sourceUnits": {"type": "string"},
                    },
                    "additionalProperties": False,
                },
                "matching": {
                    "type": "object",
                    "properties": {
                        "matchBy": {"type": "string", "enum": ["provenance", "handle", "user_key"]},
                        "keyName": {"type": "string"},
                        "rhinoKeyName": {"type": "string"},
                        "cadKeySource": {"type": "string", "enum": ["auto", "xdata", "attribute"]},
                        "xdataRegAppName": {"type": "string"},
                        "groupByKey": {"type": "boolean"},
                        "excludeLegacyUnstampedHatchBoundaries": {"type": "boolean"},
                    },
                    "additionalProperties": False,
                },
                "tolerances": {
                    "type": "object",
                    "properties": {
                        "areaRelativeTolerance": {"type": "number", "minimum": 0},
                        "areaAbsoluteTolerance": {"type": "number", "minimum": 0},
                        "positionTolerance": {"type": "number", "minimum": 0},
                        "checkPosition": {"type": "boolean"},
                        "textCaseSensitive": {"type": "boolean"},
                        "textNormalizeWhitespace": {"type": "boolean"},
                    },
                    "additionalProperties": False,
                },
                "ownershipManifest": {
                    "type": "object",
                    "properties": {
                        "layers": {"type": "object", "additionalProperties": {"type": "string", "enum": ["rhino_owned", "dwg_owned", "shared", "ignored"]}},
                        "defaultOwner": {"type": "string", "enum": ["rhino_owned", "dwg_owned", "shared", "ignored"]},
                    },
                    "additionalProperties": False,
                },
                "includeMatched": {"type": "boolean", "description": "Include matched pairs in findings[] (default false)."},
                "maxFindings": {"type": "integer", "minimum": 1, "maximum": 2000, "description": "Maximum findings returned (1..2000, default 200)."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "additionalProperties": False,
        },
    ),
)
