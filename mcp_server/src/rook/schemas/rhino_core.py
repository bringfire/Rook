"""Core Rhino session, launch, workbench, and execute MCP tool schemas."""

from __future__ import annotations

from mcp.types import Tool


RHINO_INSTANCES_TOOLS: tuple[Tool, ...] = (
    Tool(
        name="rhino_instances",
        description="List all active Rhino instances running the Rook plugin. Returns port, process ID, start time, and document name for each instance. Use this when working with multiple Rhino windows.",
        inputSchema={"type": "object", "properties": {}, "required": []}
    ),
)


RHINO_SESSION_CORE_TOOLS: tuple[Tool, ...] = (
    Tool(
        name="rhino_sessions",
        description="List discovered Rhino sessions (one per open Rhino window) with a liveness envelope (live / unreachable / dead). Read-only: does NOT launch, target, mutate, or close anything. Distinguishes a dead process from an alive process whose RookNative listener is temporarily unreachable. Use before targeting a specific Rhino window. NOTE: distinct from `session_list`, which lists past recording sessions for replay.",
        inputSchema={"type": "object", "properties": {}, "required": []},
    ),
    Tool(
        name="rhino_session_capabilities",
        description="Resolve the live capability document for one Rhino session by its `session` id (from rhino_sessions, e.g. 'rhino-12345'). Read-only: touches only /capabilities. Returns a structured error if the session is dead (rhino_session_dead) or its listener is unreachable (rook_native_listener_unreachable).",
        inputSchema={
            "type": "object",
            "properties": {
                "session": {
                    "type": "string",
                    "description": "Session id from rhino_sessions, e.g. 'rhino-12345'.",
                }
            },
            "required": ["session"],
        },
    ),
    Tool(
        name="rhino_set_active_instance",
        description=(
            "Bind this entire MCP server process to a specific Rhino instance by port, "
            "process ID, or document/window-title match. Prefer passing per-call `session` "
            "(from rhino_instances or rhino_sessions) when running shared clients or concurrent chats."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "port": {"type": "integer", "description": "Rook bridge port to bind."},
                "process_id": {"type": "integer", "description": "Rhino process ID to bind."},
                "match": {"type": "string", "description": "Substring to match against document name, path, or window title."},
            },
            "required": [],
        },
    ),
    Tool(
        name="rhino_get_active_instance",
        description="Return the current active Rhino binding for this MCP server process, including stale-bind diagnostics.",
        inputSchema={"type": "object", "properties": {}, "required": []},
    ),
    Tool(
        name="rhino_clear_active_instance",
        description="Clear the active Rhino binding and return to automatic target selection.",
        inputSchema={"type": "object", "properties": {}, "required": []},
    ),
        Tool(
            name="rhino_launch",
            description="""Compatibility launcher for Rhino availability. If Rhino is already reachable, returns already_running without changing the active binding. If Rhino is not reachable, delegates to rhino_workbench_launch and returns that owned workbench launch envelope.

Prefer rhino_workbench_launch for new automation that needs an owned disposable Rhino session. Safe to call multiple times.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "timeout": {
                        "type": "integer",
                        "description": "Max seconds to wait for owned workbench readiness (default: 90). Maps to readinessTimeoutSeconds."
                    },
                    "rhino_version": {
                        "type": "string",
                        "enum": ["auto", "8", "9"],
                        "default": "auto",
                        "description": "Target Rhino major version ('auto', '8', or '9'; default 'auto' prefers Rhino 8 when installed, else Rhino 9)."
                    },
                },
                "required": []
            }
        ),
    Tool(
        name="rhino_workbench_launch",
        description="Launch an OWNED, disposable Workbench Rhino and wait for it to bind. "
                    "Returns a session id you can route work to. Owned by this runtime only.",
        inputSchema={"type": "object", "properties": {
            "readinessTimeoutSeconds": {"type": "integer", "description": "Bind wait (default 90)."},
            "rhino_version": {
                "type": "string",
                "enum": ["auto", "8", "9"],
                "default": "auto",
                "description": "Target Rhino major version ('auto', '8', or '9'; default 'auto').",
            },
        }},
    ),
    Tool(
        name="rhino_workbench_list",
        description="List the Workbench sessions this MCP runtime owns (with liveness). "
                    "Use rhino_sessions for the full discovered fleet.",
        inputSchema={"type": "object", "properties": {}},
    ),
    Tool(
        name="rhino_workbench_close",
        description="Close/dispose an OWNED Workbench session (discards unsaved document "
                    "state by design). Only sessions launched by this runtime can be closed.",
        inputSchema={"type": "object", "properties": {
            "session": {"type": "string", "description": "Session id from rhino_workbench_list."},
            "graceful": {"type": "boolean", "description": "Attempt WM_CLOSE first (may stall on a dirty doc)."}},
            "required": ["session"]},
    ),
    Tool(
        name="rhino_artifacts",
        description="List durable artifacts this runtime has perceived or registered "
                    "(saved files that persist after their producing session is gone). "
                    "Optional 'id' or 'path' returns a single artifact.",
        inputSchema={"type": "object", "properties": {
            "id": {"type": "string", "description": "artifact id"},
            "path": {"type": "string", "description": "file path"}}},
    ),
    Tool(
        name="rhino_artifact_register",
        description="Register an EXISTING durable file as an artifact in scope "
                    "(a coordinator/user assertion). Records a registry row; never "
                    "deletes or edits the file.",
        inputSchema={"type": "object", "properties": {
            "path": {"type": "string", "description": "path to an existing file"}},
            "required": ["path"]},
    ),
    Tool(
        name="rhino_artifact_refresh",
        description="Re-check an artifact's file state (present/missing/unreachable). "
                    "Never touches the file. Select by 'id' or 'path'.",
        inputSchema={"type": "object", "properties": {
            "id": {"type": "string"}, "path": {"type": "string"}}},
    ),
    Tool(
        name="rhino_artifact_deregister",
        description="Forget an artifact's registry row. Does NOT delete the .3dm. "
                    "Select by 'id' or 'path'.",
        inputSchema={"type": "object", "properties": {
            "id": {"type": "string"}, "path": {"type": "string"}}},
    ),
    Tool(
        name="rhino_mesh2splat_export",
        description="Capture selected Rhino mesh geometry, build a GLB, run Mesh2Splat, "
                    "validate the PLY, and register the produced GLB/PLY artifacts.",
        inputSchema={"type": "object", "properties": {
            "outputDirectory": {"type": "string", "description": "Absolute output directory for a new mesh2splat run folder."},
            "format": {"type": "string", "enum": ["compressed-pbr", "standard"]},
            "samplingResolution": {"type": "integer"},
            "unitsMode": {"type": "string", "enum": ["meters", "raw"]},
            "allowLargeOutput": {"type": "boolean"},
            "allowNetworkTextures": {"type": "boolean"},
            "preserveDebugArtifacts": {"type": "boolean"},
            "object_ids": {"type": "array", "items": {"type": "string"}},
            "allowPartial": {"type": "boolean"},
            "mesh2splatPath": {"type": "string"},
            "mesh2splatWorkingDirectory": {"type": "string"},
            "mesh2splatTimeoutSeconds": {"type": "integer"}},
            "required": ["outputDirectory"]},
    ),
    Tool(
        name="rhino_work_unit_register",
        description="Register a coordinator Work Unit (an assignment: role/constraints/expected "
                    "output). Coordinator-plane intent; no Rhino. Returns its workUnitId.",
        inputSchema={"type": "object", "properties": {
            "label": {"type": "string"}, "role": {"type": "string"},
            "metadata": {"type": "object"}, "workUnitId": {"type": "string"}},
            "required": ["label"]},
    ),
    Tool(
        name="rhino_work_unit_link_artifact",
        description="Link a registered P6 artifact to a Work Unit as produced/consumed "
                    "(provenance). Requires the artifact be REGISTERED (present not required).",
        inputSchema={"type": "object", "properties": {
            "workUnitId": {"type": "string"}, "artifactId": {"type": "string"},
            "relation": {"type": "string", "enum": ["produced", "consumed"]}},
            "required": ["workUnitId", "artifactId", "relation"]},
    ),
    Tool(
        name="rhino_merge_contract_record",
        description="Record fan-in INTENT: a merge contract (sources -> target, declared "
                    "strategy). Records only; executes nothing. All referenced artifacts must be "
                    "registered + present in P6.",
        inputSchema={"type": "object", "properties": {
            "targetArtifactId": {"type": "string"},
            "sourceArtifactIds": {"type": "array", "items": {"type": "string"}},
            "mergeKind": {"type": "string",
                          "enum": ["worksession", "import", "linked_block", "reference", "block", "report"]},
            "refreshPolicy": {"type": "string", "enum": ["refresh_after_save", "refresh_on_demand"]},
            "workUnitId": {"type": "string"}},
            "required": ["targetArtifactId", "sourceArtifactIds", "mergeKind", "refreshPolicy"]},
    ),
    Tool(
        name="rhino_merge_contract_validate",
        description="Validate merge contracts (well-formed + every artifact registered+present + "
                    "acyclic) and return the topological CONTRACT recompose order. Pure / on-demand; "
                    "no execution. Omit contractId to validate the whole graph.",
        inputSchema={"type": "object", "properties": {"contractId": {"type": "string"}}},
    ),
    Tool(
        name="rhino_work_units",
        description="List Work Units with their linked artifacts AND merge contracts "
                    "(what fan-in intent belongs to each assignment). Optional workUnitId.",
        inputSchema={"type": "object", "properties": {"workUnitId": {"type": "string"}}},
    ),
    Tool(
        name="rhino_declared_target_declare",
        description="Declare coordinator intent toward a master/anchor file BEFORE it exists "
                    "(intendedPath -> predicted artifact id). Records intent only; no P6 write, "
                    "no Rhino. Optional workUnitId links it to an assignment.",
        inputSchema={"type": "object", "properties": {
            "intendedPath": {"type": "string"}, "label": {"type": "string"},
            "workUnitId": {"type": "string"}},
            "required": ["intendedPath"]},
    ),
    Tool(
        name="rhino_declared_target_promote",
        description="Materialize a declared target: register the now-saved file through P6, "
                    "verify path identity, and bind it. The ONLY state transition; idempotent. No Rhino.",
        inputSchema={"type": "object", "properties": {
            "declaredTargetId": {"type": "string"}},
            "required": ["declaredTargetId"]},
    ),
    Tool(
        name="rhino_declared_targets",
        description="List/inspect declared targets with computed observations (fileState, "
                    "promotable, promotionBlockedReason, ...). Read-only; never transitions. "
                    "Optional declaredTargetId.",
        inputSchema={"type": "object", "properties": {"declaredTargetId": {"type": "string"}}},
    ),
    Tool(
        name="rhino_planned_contract_record",
        description="Record a PLANNED merge contract over typed refs ({kind:'artifact'|'declared_target', "
                    "id}) — future fan-in intent before every artifact exists. Records intent only; no "
                    "execution, no Rhino. P6 needed only when an artifact ref is present.",
        inputSchema={"type": "object", "properties": {
            "target": {"type": "object", "properties": {"kind": {"type": "string"}, "id": {"type": "string"}}},
            "sources": {"type": "array", "items": {"type": "object",
                        "properties": {"kind": {"type": "string"}, "id": {"type": "string"}}}},
            "mergeKind": {"type": "string",
                          "enum": ["worksession", "import", "linked_block", "reference", "block", "report"]},
            "refreshPolicy": {"type": "string", "enum": ["refresh_after_save", "refresh_on_demand"]},
            "workUnitId": {"type": "string"}},
            "required": ["target", "sources", "mergeKind", "refreshPolicy"]},
    ),
    Tool(
        name="rhino_planned_contract_activate",
        description="Activate ONE planned contract into a strict present-only merge_contract — idempotent, "
                    "fail-closed with all blockers, one atomic P7 transaction. Requires every ref present/"
                    "materialized. No Rhino.",
        inputSchema={"type": "object", "properties": {"plannedContractId": {"type": "string"}},
            "required": ["plannedContractId"]},
    ),
    Tool(
        name="rhino_planned_contracts",
        description="List/inspect planned contracts with computed observations (activatable, blockers, "
                    "resolved ids) and, whole-graph, plannedContractOrder/edges/graphOk. Read-only; never "
                    "transitions. Optional plannedContractId.",
        inputSchema={"type": "object", "properties": {"plannedContractId": {"type": "string"}}},
    ),
    Tool(
        name="rhino_merge_contract_execute",
        description="EXECUTE a strict linked_block merge contract into a Rhino document: ensure "
                    "each source artifact is a deterministic linked block in the target, then save. "
                    "Requires an explicit `session` whose active document IS the contract target "
                    "(verified); no ambient routing. Slice 4 supports merge_kind='linked_block' only; "
                    "other kinds return unsupported_merge_kind. `expectedMergeKind` is a required "
                    "caller-intent guard. dryRun=true previews per-source actions + blockers with no "
                    "mutation and no save. Idempotent; writes nothing durable.",
        inputSchema={"type": "object", "properties": {
            "contractId": {"type": "string"},
            "session": {"type": "string", "description": "rhino-<pid> from rhino_sessions"},
            "expectedMergeKind": {"type": "string",
                "enum": ["worksession", "import", "linked_block", "reference", "block", "report"]},
            "dryRun": {"type": "boolean", "default": False}},
            "required": ["contractId", "session", "expectedMergeKind"]},
    ),
    Tool(
        name="rhino_ping",
        description="Check if Rhino bridge is running and responsive. Optional 'port' parameter to ping a specific instance.",
        inputSchema={
            "type": "object",
            "properties": {
                "port": {"type": "integer", "description": "Specific port to ping (for multi-instance)"}
            },
            "required": []
        }
    ),
    Tool(
        name="rhino_document",
        description=(
            "Get information about the current Rhino document including name, units, object count, "
            "and a summary of objects. objectCount is every undeleted object in the model, including "
            "hidden objects, objects on turned-off layers and lights; unlistedObjectCount is how many "
            "of those rhino_objects leaves out unless includeUnlisted is true. Geometry inside block "
            "definitions and worksession reference objects are not counted."
        ),
        inputSchema={"type": "object", "properties": {}, "required": []}
    ),
    Tool(
        name="rhino_layers",
        description=(
            "Get all layers in the current document with their properties (color, visibility, etc). "
            "Each layer's objectCount is every undeleted object on it, including hidden objects, "
            "lights and, when the layer is turned off, all of its objects, so it matches "
            "rhino_layer_dependencies.directObjects and does not drop to 0 when a layer is turned "
            "off. unlistedObjectCount is how many of those rhino_objects leaves out unless "
            "includeUnlisted is true. Geometry inside block definitions and worksession reference "
            "objects are not counted, so objectCount 0 does not by itself mean the layer can be "
            "deleted: rhino_layer_dependencies reports block-definition use and canDelete."
        ),
        inputSchema={"type": "object", "properties": {}, "required": []}
    ),
    Tool(
        name="rhino_objects",
        description=(
            "Query objects in the document with optional filters. By default this lists normal "
            "and locked objects on layers that are turned on; hidden objects, objects on a "
            "turned-off layer and lights are left out and counted in unlistedCount, so "
            "totalCount 0 with unlistedCount > 0 means the matches exist but are not listed. "
            "unlistedByReason splits that count into hidden, layerOff and light. "
            "Pass `includeUnlisted: true` to list them too. "
            "Each object says what state it is in: `mode` is the object's own mode (normal, "
            "locked or hidden; rhino_geometry and rhino_block_objects_detailed report the same "
            "fields), `layerVisible` is false when its layer is turned off, and "
            "`layerLocked` is true when its layer is locked; `visible` is false when either the "
            "object is hidden or its layer is off. Read these before acting: a hidden or "
            "off-layer object cannot be selected, rhino_delete refuses mode hidden unless its "
            "includeHidden is passed, and refuses mode locked or layerLocked always. "
            "`bbox` fits the visible geometry and `bboxMethod` says how it was read, as in "
            "rhino_measure_bbox, except for block instances: their box is marked loose_block and "
            "may be larger than the visible geometry, so use rhino_measure_bbox for their size. "
            "bboxSampled is explained there too. "
            "`bbox` is null, with bboxMethod unavailable, for an object that has no box. "
            "Geometry inside block definitions and worksession reference objects are never listed."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "layer": {"type": "string", "description": "Filter by layer path"},
                "type": {
                    "type": "string",
                    "description": (
                        "Filter by object type (case-insensitive). Accepted values: "
                        "Point, PointSet, Curve, Surface, Brep, Mesh, Light, Annotation, "
                        "InstanceReference, TextDot, Hatch, SubD, Extrusion, ClipPlane, Detail. "
                        "Any other value is rejected with invalid_input (it does not "
                        "fall back to returning every object). Light matches only with "
                        "includeUnlisted true."
                    ),
                },
                "includeUnlisted": {
                    "type": "boolean",
                    "description": (
                        "Opt-in, default false. Also list what unlistedCount counts: hidden "
                        "objects, objects on turned-off layers and lights, i.e. every "
                        "undeleted object in the model (not block-definition geometry or "
                        "worksession reference objects). This route has no includeHidden; "
                        "sending it is rejected."
                    ),
                },
                "name": {"type": "string", "description": "Filter by name (partial match)"},
                "limit": {"type": "integer", "description": "Maximum objects to return (default 100, max 500)"},
                "offset": {"type": "integer", "description": "Skip this many objects (for pagination)"}
            },
            "required": []
        }
    ),
    Tool(
        name="rhino_selection",
        description=(
            "Get currently selected objects in Rhino. Each object carries the same state fields "
            "as in rhino_objects (mode, layerVisible and layerLocked) and the same bbox and "
            "bboxMethod, including loose_block for block instances."
        ),
        inputSchema={"type": "object", "properties": {}, "required": []}
    ),
    Tool(
        name="rhino_select",
        description=(
            "Select objects by IDs, layer, name, wildcard name pattern, "
            "or bounding-box volume. Predicates add up: with several in one call, "
            "every object that matches any of them is selected, not only those that "
            "match all. selectedCount counts matches, so an object matched by two "
            "predicates counts twice; rhino_selection lists what is selected. "
            "Name predicates: `name` is exact-match (case-insensitive); "
            "`namePattern` is wildcard (`*` / `?`) — both present in the "
            "same request is rejected with invalid_input (semantically "
            "overlapping predicates on the same field; caller confusion). "
            "Bounding-box predicates: nested `bbox: {min:[x,y,z], "
            "max:[x,y,z]}` is the router-advertised shape; legacy flat "
            "`bboxMin`/`bboxMax` are accepted for backwards compatibility. "
            "Flat takes precedence when both are present. The volume is tested "
            "against the box of each object's visible geometry, blocks included, as "
            "rhino_measure_bbox reports it, so objects on a turned-off layer inside a "
            "block count although they are not drawn: an object is selected when that box lies "
            "wholly inside the volume or its center does. An object that only reaches "
            "into the volume is not selected. bboxInexactCount and "
            "bboxInexactObjects (first 20) appear only when some objects had no exact "
            "box and were tested with a larger or incomplete one, or had none, such as an "
            "empty block, and were not selected. notSelectedCount and notSelectedIds (first 20) "
            "appear only when Rhino refused to select a match. "
            "Layer predicate: `layer` matches only objects directly on that "
            "layer, so a parent layer whose objects all sit on sub-layers "
            "selects 0 objects. Pass `includeSublayers: true` to also select "
            "objects on every layer nested below it."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "ids": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "List of object GUIDs to select."
                },
                "layer": {
                    "type": "string",
                    "description": "Select all objects directly on this layer (sub-layers excluded unless includeSublayers is true).",
                },
                "includeSublayers": {
                    "type": "boolean",
                    "description": "Opt-in, default false. With `layer`, also select objects on all layers nested below it. Requires `layer`.",
                },
                "name": {
                    "type": "string",
                    "description": "Exact-match name predicate (case-insensitive). Mutually exclusive with namePattern — both in one request → invalid_input.",
                },
                "namePattern": {
                    "type": "string",
                    "description": "Wildcard name pattern (* and ?). Legacy predicate — mutually exclusive with `name`.",
                },
                "bbox": {
                    "type": "object",
                    "description": "Bounding-box filter (router-advertised shape). `min` and `max` each [x,y,z]. Selects objects whose own box, or its center, is inside.",
                    "properties": {
                        "min": {"type": "array", "items": {"type": "number"}, "minItems": 3, "maxItems": 3},
                        "max": {"type": "array", "items": {"type": "number"}, "minItems": 3, "maxItems": 3},
                    },
                },
                "bboxMin": {
                    "type": "array",
                    "items": {"type": "number"},
                    "minItems": 3, "maxItems": 3,
                    "description": "Legacy flat bbox min [x,y,z]. Takes precedence over nested `bbox` when both present.",
                },
                "bboxMax": {
                    "type": "array",
                    "items": {"type": "number"},
                    "minItems": 3, "maxItems": 3,
                    "description": "Legacy flat bbox max [x,y,z].",
                },
                "clear": {"type": "boolean", "description": "Clear existing selection first (default true)."}
            },
            "required": []
        }
    ),
    Tool(
        name="rhino_geometry",
        description=(
            "Get detailed geometry information for a specific object by ID. The result carries "
            "the same state fields as rhino_objects: mode (normal, locked or hidden; "
            "instanceDefinition for a block definition's member), layerVisible and layerLocked, "
            "and a bbox and bboxMethod as in rhino_measure_bbox, tight for block instances too. "
            "bbox is null, with bboxMethod unavailable, for an object that has no box, such as "
            "an instance of an empty block. For a block that cannot be read in full bboxMethod is "
            "incomplete and bboxIssue says why."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "id": {"type": "string", "description": "Object GUID"}
            },
            "required": ["id"]
        }
    ),
    Tool(
        name="rhino_execute",
        description=(
            "Execute a Python script in Rhino using rhinoscriptsyntax. Use 'import rhinoscriptsyntax as rs' "
            "for geometry operations. When Rhino runs inside Revit (Rhino.Inside.Revit), this script can "
            "read the Revit API but cannot change the Revit model: it runs outside Revit's API context, "
            "where starting a transaction fails. To change the Revit model use rookbim_run_transaction."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "code": {"type": "string", "description": "Python code to execute"}
            },
            "required": ["code"]
        }
    ),
)
