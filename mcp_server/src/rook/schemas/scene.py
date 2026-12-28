"""Semantic scene graph MCP tool schemas."""

from __future__ import annotations

from mcp.types import Tool


SCENE_TOOLS: tuple[Tool, ...] = (
        Tool(
            name="scene_graph",
            description="""Get the scene graph — a spatial map of all objects in the Rhino scene with their classifications, metrics, and relationships (contains, supports, adjacent, above/below, near).

Use action:
- "graph" (default): returns GET /scene/graph with depth ("summary", "compact", or "full")
- "geometry_features": computes bounded exact ON_MassProperties (true volume, area, fill ratio) for up to 64 object_ids

Use depth to control detail for action="graph":
- "summary": counts and classification breakdown only
- "compact": node names/labels + edge list (default)
- "full": complete metrics, OBB, topology, provenance, and edge data

At "full" each node says how it was measured. bboxMethod is as in rhino_measure_bbox, plus sdk_block: Rhino's own box of a block instance, close to but not checked against its members. Relationships and shape metrics come from this box, so with a loose_fallback, loose_block or incomplete box they are approximate. obb.method is one of the same values, or sample_points (from points on the geometry or its untrimmed surfaces, so it can be too small or too large) or world_box (no oriented box; the axes are the world's). obbMethod and aabbMethod say the same for the fill ratios of "geometry_features". Objects without any box are not in the graph; unmeasuredCount and unmeasuredIds (first 20) report them when there are any.

Large scenes exceeding the edge/byte safety cap (>5,000 edges or >1 MB) return a structured `payload_too_large` error instead of overflowing the MCP transport; use depth="summary" or `scene_query` with layer/object_ids/bbox filters.

The graph updates automatically as objects are created/modified/deleted. Call scene_graph first to understand the spatial layout before modifying objects.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "action": {
                        "type": "string",
                        "enum": ["graph", "geometry_features"],
                        "description": "Operation: 'graph' (default) or 'geometry_features'"
                    },
                    "depth": {
                        "type": "string",
                        "enum": ["summary", "compact", "full"],
                        "description": "Detail level for action='graph' (default: compact)"
                    },
                    "object_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Object GUIDs for action='geometry_features' (up to 64 objects)"
                    },
                    "max_objects": {
                        "type": "integer",
                        "description": "Maximum object_ids to evaluate in one geometry_features batch (1-64, default 64)"
                    },
                    "port": {"type": "integer", "description": "Rhino instance port"}
                },
                "required": []
            }
        ),
        Tool(
            name="scene_context",
            description="""Get natural-language spatial context for specific objects. Returns a human-readable summary including classification, dimensions, layer, provenance (who created it and why), and all spatial relationships with neighbors.

Use this before modifying objects to understand their spatial role.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "object_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "GUIDs of objects to get context for"
                    },
                    "sync": {
                        "type": "boolean",
                        "description": "Whether to sync from Rhino before rendering context. Default true. Use false after scene_project_bim_relationships to preserve Python-only BIM projection facts."
                    },
                    "port": {"type": "integer", "description": "Rhino instance port"}
                },
                "required": ["object_ids"]
            }
        ),
        Tool(
            name="scene_query",
            description="""Query the scene graph with filters. Returns a subgraph matching ALL specified criteria (AND logic).

Filter by any combination of: object IDs, layers, relationship types, bounding box region, or shape classifications.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "object_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Filter to these specific object GUIDs"
                    },
                    "layers": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Filter by layer name (substring match, case-insensitive)"
                    },
                    "relationship_types": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Filter edges: contains, supports, adjacent, above, near, intersects"
                    },
                    "shape_classes": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Filter by shape class or domain label (e.g., wall, floor, column)"
                    },
                    "bbox": {
                        "type": "object",
                        "properties": {
                            "min": {"type": "array", "items": {"type": "number"}, "description": "[x, y, z]"},
                            "max": {"type": "array", "items": {"type": "number"}, "description": "[x, y, z]"}
                        },
                        "description": "Bounding box region filter"
                    },
                    "depth": {
                        "type": "string",
                        "enum": ["summary", "compact", "full"],
                        "description": "Detail level (default: compact)"
                    },
                    "port": {"type": "integer", "description": "Rhino instance port"}
                },
                "required": []
            }
        ),
    Tool(
        name="scene_stats",
        description="Get scene graph statistics: node/edge counts, classification breakdown, relationship type distribution, and graph connectivity metrics.",
        inputSchema={
            "type": "object",
            "properties": {
                "port": {"type": "integer", "description": "Rhino instance port"}
            },
            "required": []
        }
    ),
        Tool(
            name="scene_exact_neighbors",
            description="""Project EXACT (OCCT shared-face) adjacency for specific objects into the scene graph.

For each object id, computes precise boundary adjacency via the native OCCT engine and returns its exact neighbors with shared-face area and face-pair detail. Use this when approximate bbox 'adjacent' is not enough and you need to know what *actually* touches an object (e.g. which walls truly abut a floorplate). Progressive disclosure: call again with newly discovered neighbor ids to expand the exact frontier. Approximate bbox edges are preserved and annotated, never replaced.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "object_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "GUIDs to compute exact neighbors for (1..N)",
                    },
                    "candidate_scope": {
                        "type": "string",
                        "enum": ["broad_phase_default"],
                        "description": "Candidate-set policy (v1: broad_phase_default only)",
                    },
                    "port": {"type": "integer", "description": "Rhino instance port"},
                },
                "required": ["object_ids"],
            },
        ),
        Tool(
            name="scene_refine_containment",
            description="""Refine APPROXIMATE bbox `contains` relationships into SEMANTIC, confidence-scored containment for specific objects.

For each object id, evaluates the existing bbox `contains` candidates it participates in (as container and as contained) using evidence already in the scene graph (bbox clearance, geometry type, classification, layer), and returns a verdict (contains_semantic / insufficient_evidence / disqualified) with ordinal confidence (high/medium/low) and an explicit evidence list. Semantic, never geometrically exact. Use it when bbox 'contains' is too coarse and you need to know whether an object is genuinely inside another. Approximate bbox edges are preserved and annotated, never replaced.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "object_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "GUIDs to refine containment for (1..N)",
                    },
                    "port": {"type": "integer", "description": "Rhino instance port"},
                },
                "required": ["object_ids"],
            },
        ),
        Tool(
            name="scene_project_bim_relationships",
            description="""Project Revit/BIM relationship sidecar facts into the in-memory scene graph read model.

Syncs the scene graph, reads object user strings via /usertext/object-get, joins scene objects to sidecar elements by revit.uniqueId, then upserts BIM host, room, and level relationship facts. This is read-only with respect to Rhino/Revit documents and mutates only the MCP scene graph read model.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "sidecar_path": {
                        "type": "string",
                        "description": "Path to the exported BIM relationship sidecar JSON file",
                    },
                    "object_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Optional scene object ids to treat as primary eligible objects",
                    },
                    "category_filters": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Optional Revit category names to include after hydration/join",
                    },
                    "include_rooms": {
                        "type": "boolean",
                        "description": "Whether to project room reference nodes and room edges (default: true)",
                    },
                    "include_levels": {
                        "type": "boolean",
                        "description": "Whether to project level reference nodes and level edges (default: true)",
                    },
                    "port": {"type": "integer", "description": "Rhino instance port"},
                },
                "required": ["sidecar_path"],
            },
        ),
        Tool(
            name="scene_project_relationship_facts",
            description="""Project authored relationship facts from Rhino object user strings into the in-memory scene graph read model.

Creates semantic owner-object-to-owner-object edges such as member -> joint with relationship="connects". Use scene_context(sync=false) after this tool to inspect Python-only projected facts. This tool reads Rhino object user text and mutates only the Python scene graph mirror; it does not mutate Rhino geometry, object attributes, layers, blocks, or document user text.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "graph_source": {
                        "type": "string",
                        "description": "Optional graph source filter, for example pearson_robot_skeleton_graph",
                    },
                    "graph_revision": {
                        "type": "string",
                        "description": "Optional graph revision filter, for example g002",
                    },
                    "poses": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Optional pose filter. Scoped projection preserves out-of-scope poses.",
                    },
                    "object_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Optional primary owner object scope. Resolution still hydrates the full current scene.",
                    },
                    "source_mode": {
                        "type": "string",
                        "enum": ["authored_graph_user_strings"],
                        "description": "Relationship fact source mode. v1 supports authored_graph_user_strings only.",
                    },
                    "strict": {
                        "type": "boolean",
                        "description": "If true, malformed facts fail the tool instead of returning diagnostics.",
                    },
                    "port": {"type": "integer", "description": "Rhino instance port"},
                },
                "required": [],
            },
        ),
        Tool(
            name="scene_semantic_relationships",
            description="""Inspect already-projected semantic relationship facts for selected scene objects.

Reads only relationship_fact_v1 edges from the current in-memory Python scene graph. Requires object_ids. Does not sync, project, infer, mutate Rhino, or include fuzzy spatial edges.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "object_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Required selected scene object ids to inspect",
                    },
                    "graph_source": {"type": "string", "description": "Optional graphSource filter"},
                    "graph_revision": {"type": "string", "description": "Optional graphRevision filter"},
                    "poses": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Optional pose filter",
                    },
                    "relationship_types": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Optional relationship type filter, for example connects",
                    },
                    "status": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Optional status filter, for example accepted",
                    },
                    "provenance": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Optional provenance filter, for example authored_assembly_graph",
                    },
                    "direction": {
                        "type": "string",
                        "enum": ["both", "outgoing", "incoming"],
                        "description": "Relationship direction relative to each selected object",
                    },
                },
                "required": ["object_ids"],
            },
        ),
        Tool(
            name="scene_relationship_evidence",
            description="""Measure feature-marker-position evidence for already-projected relationship facts.

Reads relationship_fact_v1 edges from the current in-memory scene graph and reads Rhino user text only for their feature marker object ids. Does not sync, project, infer, mutate Rhino, inspect owner geometry, or change relationship status.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "object_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Optional owner object ids; include facts touching any supplied owner id",
                    },
                    "graph_source": {"type": "string", "description": "Optional graphSource filter"},
                    "graph_revision": {"type": "string", "description": "Optional graphRevision filter"},
                    "poses": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Optional pose filter",
                    },
                    "relationship_types": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Optional relationship type filter",
                    },
                    "relationship_fact_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Optional relationshipFactId filter",
                    },
                    "tolerance_m": {
                        "type": "number",
                        "description": "Distance tolerance in meters for withinTolerance; default 0.01",
                    },
                    "port": {"type": "integer", "description": "Rhino instance port"},
                },
                "required": [],
            },
        ),
        Tool(
            name="scene_relationship_profile",
            description="""Read the active relationship vocabulary profile.

Returns the built-in default profile unless project_root is supplied. If project_root is supplied, it must be an absolute existing directory and may contain .rook/relationship_profile.json as an opt-in project override. Does not sync, mutate Rhino, infer relationships, or read process cwd.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "project_root": {
                        "type": "string",
                        "description": "Optional absolute project root containing .rook/relationship_profile.json",
                    },
                },
                "required": [],
            },
        ),
        Tool(
            name="scene_object_semantic_context",
            description="""Build compact semantic context cards for selected scene objects.

Reads only already-projected relationship_fact_v1 edges from the current in-memory Python scene graph through the semantic relationship inspector. Requires object_ids. Does not sync, project, infer, mutate Rhino, use a port, expand block definitions, or include fuzzy spatial edges.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "object_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Required selected scene object ids to summarize",
                    },
                    "graph_source": {"type": "string", "description": "Optional graphSource filter"},
                    "graph_revision": {"type": "string", "description": "Optional graphRevision filter"},
                    "poses": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Optional pose filter",
                    },
                    "relationship_types": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Optional relationship type filter, for example connects",
                    },
                    "status": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Optional status filter, for example accepted",
                    },
                    "provenance": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Optional provenance filter, for example authored_assembly_graph",
                    },
                    "direction": {
                        "type": "string",
                        "enum": ["both", "outgoing", "incoming"],
                        "description": "Relationship direction relative to each selected object",
                    },
                    "max_groups": {
                        "type": "integer",
                        "description": "Maximum groups per card. Must be a positive integer.",
                    },
                    "max_facts_per_group": {
                        "type": "integer",
                        "description": "Maximum sample facts per group. Must be a positive integer.",
                    },
                    "project_root": {
                        "type": "string",
                        "description": "Optional absolute project root containing .rook/relationship_profile.json for additive card labels/categories.",
                    },
                },
                "required": ["object_ids"],
            },
        ),
        Tool(
            name="scene_bim_facts",
            description="""Query already-projected RookBIM facts from the current in-memory Python scene graph mirror.

Reads only the current in-memory projected graph. Does not sync Rhino. Does not call Rhino or Revit routes. Run scene_project_bim_relationships first.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "mode": {
                        "type": "string",
                        "enum": [
                            "object_context",
                            "room_members",
                            "level_members",
                            "hosted_elements",
                            "relationship_scan",
                        ],
                        "description": "BIM facts query mode",
                    },
                    "object_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Optional scene object ids for object_context mode",
                    },
                    "room_id": {"type": "string", "description": "Room node id, unique id, number, or display name"},
                    "room_name": {"type": "string", "description": "Room name or display name"},
                    "level_name": {"type": "string", "description": "Level name or display name"},
                    "host_object_id": {"type": "string", "description": "Scene object id to query hosted elements for"},
                    "detail": {
                        "type": "string",
                        "enum": ["ids", "compact", "full"],
                        "description": "Result detail level. Default compact.",
                    },
                    "limit": {"type": "integer", "description": "Result limit, clamped by mode."},
                    "sample_limit": {
                        "type": "integer",
                        "description": "Relationship scan sample limit, clamped by mode.",
                    },
                },
                "required": ["mode"],
            },
        ),
        Tool(
            name="scene_classify",
            description="""Force reclassification of objects in the scene graph. Optionally switch the domain profile (general or architecture).

Use this after bulk geometry changes, or to switch between general-purpose labels (panel, slab, block) and architecture-specific labels (wall, floor, column, beam).""",
            inputSchema={
                "type": "object",
                "properties": {
                    "profile": {
                        "type": "string",
                        "enum": ["general", "architecture"],
                        "description": "Domain profile for classification"
                    },
                    "object_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Specific objects to reclassify (default: all)"
                    },
                    "port": {"type": "integer", "description": "Rhino instance port"}
                },
                "required": []
            }
        ),
        Tool(
            name="scene_overlay",
            description="""Toggle the scene graph viewport overlay in Rhino. Shows colored relationship lines between objects and floating classification labels.

Colors: red=supports, blue=contains, green=adjacent, yellow=near, gray=intersects, orange=above.
Labels show domain classification (e.g. WALL, FLOOR) or shape class (e.g. vertical-planar).""",
            inputSchema={
                "type": "object",
                "properties": {
                    "enabled": {
                        "type": "boolean",
                        "description": "Turn overlay on or off"
                    },
                    "show_labels": {
                        "type": "boolean",
                        "description": "Show classification labels above objects (default: true)"
                    },
                    "show_edges": {
                        "type": "boolean",
                        "description": "Show relationship lines between objects (default: true)"
                    },
                    "port": {"type": "integer", "description": "Rhino instance port"}
                },
                "required": []
            }
        ),
)
