"""Rhino UV/box mapping, mesh/splat, and game export MCP tool schemas."""

from __future__ import annotations

from mcp.types import Tool


RHINO_UV_AND_EXPORT_TOOLS: tuple[Tool, ...] = (
    Tool(
        name="rhino_apply_uv_box_mapping",
        description="Apply renderer-independent box UV mapping directly to Breps, Extrusions and Meshes without prompts. Auto orientation uses dominant straight/crease edges in XY; use frame for tilted objects or explicit grain direction. Defaults to a one-meter repeat. Preserves other mapping channels and selection. Inspect returned per-object errors and mapped_count. Sizes and centers are those of the visible geometry; bboxMethod says how each object was measured, as in rhino_measure_bbox.",
        inputSchema={
            "type": "object",
            "properties": {
                "ids": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Rhino object GUIDs to apply box mapping to"
                },
                "scale": {
                    "type": "number",
                    "exclusiveMinimum": 0,
                    "description": "Document units per UV unit (default: auto from doc units, e.g. 1000 for mm = 1 meter)"
                },
                "repeat": {
                    "type": "array",
                    "items": {"type": "number", "exclusiveMinimum": 0},
                    "minItems": 3,
                    "maxItems": 3,
                    "description": "Optional positive X/Y/Z repeat dimensions in document units along the mapping frame axes. Overrides uniform scale."
                },
                "frame": {
                    "type": "object",
                    "description": "Optional mapping frame. Supply both perpendicular nonzero axes to override automatic XY direction. Origin alone changes the pattern anchor; omitted origin uses each object's oriented bounds centre. Use shared axes and origin for continuity across objects.",
                    "properties": {
                        "origin": {"type": "array", "items": {"type": "number"}, "minItems": 3, "maxItems": 3},
                        "x_axis": {"type": "array", "items": {"type": "number"}, "minItems": 3, "maxItems": 3},
                        "y_axis": {"type": "array", "items": {"type": "number"}, "minItems": 3, "maxItems": 3}
                    }
                },
                "channel": {
                    "type": "integer",
                    "minimum": 1,
                    "maximum": 2147483647,
                    "description": "Positive non-reserved texture mapping channel (default: 1); replaces only this channel"
                }
            },
            "required": ["ids"]
        }
    ),
    Tool(
        name="rhino_apply_uv_planar_mapping",
        description="Apply planar UV mapping with plane selection. Auto mode orients to geometry's dominant edge direction. Scale defaults to 1 UV unit = 1 meter (unit-aware). Sizes and centers are those of the visible geometry; bboxMethod says how each object was measured, as in rhino_measure_bbox.",
        inputSchema={
            "type": "object",
            "properties": {
                "ids": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Rhino object GUIDs to apply planar mapping to"
                },
                "plane": {
                    "type": "string",
                    "enum": ["auto", "world_xy", "world_yz", "world_zx"],
                    "description": "Mapping plane: auto (oriented to geometry), world_xy, world_yz, world_zx (default: auto)"
                },
                "scale": {
                    "type": "number",
                    "description": "Document units per UV unit (default: auto from doc units, e.g. 1000 for mm = 1 meter)"
                },
                "channel": {
                    "type": "integer",
                    "description": "Texture mapping channel (default: 1)"
                }
            },
            "required": ["ids"]
        }
    ),
    Tool(
        name="rhino_apply_uv_cylinder_mapping",
        description="Apply cylindrical UV mapping. Auto-detects cylinder axis from geometry's longest dimension. Scale defaults to 1 UV unit = 1 meter (unit-aware). Best for columns, pipes, rails, round extrusions. Sizes and centers are those of the visible geometry; bboxMethod says how each object was measured, as in rhino_measure_bbox.",
        inputSchema={
            "type": "object",
            "properties": {
                "ids": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Rhino object GUIDs to apply cylinder mapping to"
                },
                "axis": {
                    "type": "string",
                    "enum": ["auto", "x", "y", "z"],
                    "description": "Cylinder axis: auto (longest dimension), x, y, z (default: auto)"
                },
                "capped": {
                    "type": "boolean",
                    "description": "Whether to cap the cylinder ends with separate UV regions (default: true)"
                },
                "scale": {
                    "type": "number",
                    "description": "Document units per UV unit (default: auto from doc units, e.g. 1000 for mm = 1 meter)"
                },
                "channel": {
                    "type": "integer",
                    "description": "Texture mapping channel (default: 1)"
                }
            },
            "required": ["ids"]
        }
    ),
    Tool(
        name="rhino_apply_uv_sphere_mapping",
        description="Apply spherical UV mapping. Centers sphere on each object's bounding box. Scale defaults to 1 UV unit = 1 meter (unit-aware). Best for domes, balls, organic shapes. Sizes and centers are those of the visible geometry; bboxMethod says how each object was measured, as in rhino_measure_bbox.",
        inputSchema={
            "type": "object",
            "properties": {
                "ids": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Rhino object GUIDs to apply spherical mapping to"
                },
                "scale": {
                    "type": "number",
                    "description": "Document units per UV unit (default: auto from doc units, e.g. 1000 for mm = 1 meter)"
                },
                "channel": {
                    "type": "integer",
                    "description": "Texture mapping channel (default: 1)"
                }
            },
            "required": ["ids"]
        }
    ),
    Tool(
        name="rhino_tag_object_semantic",
        description="Tag Rhino objects with game export metadata (semantic type, collision, Nanite, material intent) via user strings. These tags are preserved through Datasmith import into UE5.",
        inputSchema={
            "type": "object",
            "properties": {
                "ids": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Rhino object GUIDs to tag"
                },
                "semantic_type": {
                    "type": "string",
                    "description": "Object type: wall, floor, ceiling, roof, column, beam, glass, door, window, stair, railing, prop, furniture, landscape, structural, other"
                },
                "collision": {
                    "type": "string",
                    "description": "UE5 collision type: no_collision, box, sphere, capsule, convex_decomposition, complex_as_simple, simple_as_complex"
                },
                "nanite": {
                    "type": "boolean",
                    "description": "Enable Nanite on this mesh in UE5"
                },
                "material_intent": {
                    "type": "object",
                    "description": "Material hints for UE5: {type, finish, ue_material_hint}"
                },
                "tags": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Freeform tags for filtering (e.g., ['structural', 'exterior'])"
                }
            },
            "required": ["ids"]
        }
    ),
    Tool(
        name="rhino_tag_objects_from_layers",
        description="Batch-tag all objects with game export metadata based on layer naming convention (e.g., Architecture::Walls::Exterior → wall). Tag-once semantics: skips objects already tagged.",
        inputSchema={
            "type": "object",
            "properties": {
                "mapping": {
                    "type": "object",
                    "description": "Custom layer keyword → tag mapping. Keys are keywords to match in layer path, values are {semantic_type, collision, nanite}."
                },
                "apply_defaults": {
                    "type": "boolean",
                    "description": "Use built-in defaults (Walls→wall, Floors→floor, Glass→glass, etc.). Default: true"
                }
            },
            "required": []
        }
    ),
    Tool(
        name="rhino_validate_export",
        description="Advisory pre-flight checks before game export: naked edges, manifold meshes, material assignment, semantic tagging. Never blocks export.",
        inputSchema={
            "type": "object",
            "properties": {
                "ids": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Validate specific objects (default: all)"
                },
                "selection": {
                    "type": "boolean",
                    "description": "Validate selected objects only"
                }
            },
            "required": []
        }
    ),
    Tool(
        name="rhino_export_with_manifest",
        description="Export .3dm file with a companion _manifest.json for Engram/UE5 import. The manifest carries semantic types, collision settings, Nanite hints, and material mappings matched by Rhino UUID.",
        inputSchema={
            "type": "object",
            "properties": {
                "path": {
                    "type": "string",
                    "description": "Output .3dm file path"
                },
                "selection": {
                    "type": "boolean",
                    "description": "Export only selected objects"
                },
                "ids": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Export specific objects by GUID"
                },
                "settings": {
                    "type": "object",
                    "description": "Manifest-level defaults: {tessellation, chord_tolerance, default_collision, default_nanite}"
                },
                "material_map": {
                    "type": "object",
                    "description": "Rhino material name → UE5 material config: {ue_material, ue_material_instance, parameters}"
                },
                "level_placement": {
                    "type": "object",
                    "description": "UE5 placement: {origin_offset, scale_factor, target_level}"
                }
            },
            "required": ["path"]
        }
    ),
    Tool(
        name="rhino_prepare_for_game_export",
        description="One-command game export pipeline: auto-tag objects from layers → validate geometry → export .3dm + manifest. Always runs to completion, reports all results.",
        inputSchema={
            "type": "object",
            "properties": {
                "path": {
                    "type": "string",
                    "description": "Output .3dm file path"
                },
                "selection": {
                    "type": "boolean",
                    "description": "Export only selected objects"
                },
                "ids": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Export specific objects by GUID"
                },
                "skip_tagging": {
                    "type": "boolean",
                    "description": "Skip auto-tag-from-layers step (if already tagged)"
                },
                "skip_validation": {
                    "type": "boolean",
                    "description": "Skip validation step"
                },
                "mapping": {
                    "type": "object",
                    "description": "Custom layer keyword → tag mapping (passed to tag-from-layers)"
                },
                "settings": {
                    "type": "object",
                    "description": "Manifest-level defaults (passed to export)"
                },
                "material_map": {
                    "type": "object",
                    "description": "Rhino material name → UE5 material config (passed to export)"
                },
                "level_placement": {
                    "type": "object",
                    "description": "UE5 placement config (passed to export)"
                }
            },
            "required": ["path"]
        }
    ),
)
