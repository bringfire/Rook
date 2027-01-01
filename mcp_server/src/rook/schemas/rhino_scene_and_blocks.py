"""Rhino block, annotation, Phase 4 consolidated, intersection, and brep op schemas."""

from __future__ import annotations

from mcp.types import Tool

from ._common import _point3_schema, _vector3_schema


RHINO_BLOCKS_AND_OPS_TOOLS: tuple[Tool, ...] = (
    Tool(
        name="rhino_blocks",
        description="List all block definitions in the document with their instance counts.",
        inputSchema={"type": "object", "properties": {}, "required": []}
    ),
    Tool(
        name="rhino_block_create",
        description="Create a block definition from objects. Required: name, one of (ids|objectIds), one of (basePoint|point|insertionPoint). Optional: replaceWithInstance (default true; alias deleteObjects).",
        inputSchema={
            "type": "object",
            "properties": {
                "ids": {"type": "array", "items": {"type": "string"}, "description": "Object GUIDs to include in block"},
                "objectIds": {"type": "array", "items": {"type": "string"}, "description": "Alias for ids"},
                "name": {"type": "string", "description": "Block name"},
                "basePoint": _point3_schema("Block base point [x, y, z]"),
                "point": _point3_schema("Alias for basePoint"),
                "insertionPoint": _point3_schema("Alias for basePoint"),
                "replaceWithInstance": {"type": "boolean", "description": "Replace objects with a block instance after definition creation (default true). If one is locked, hidden, on a locked layer or in a reference file, the call is refused and nothing changes: unlock or show it, or send false to keep the originals."},
                "deleteObjects": {"type": "boolean", "description": "Legacy alias for replaceWithInstance"}
            },
            "required": ["name"]
        }
    ),
        Tool(
            name="rhino_block_insert",
            description="""Insert a block instance at a specified point with optional scale and rotation. Required: name, one of (point|insertionPoint|basePoint).

Examples:
- Basic insert: {"name": "MyBlock", "point": [10, 10, 0]}
- Basic insert (alias): {"name": "MyBlock", "insertionPoint": [10, 10, 0]}
- With scale: {"name": "MyBlock", "point": [10, 10, 0], "scale": 2.0}
- With rotation: {"name": "MyBlock", "point": [10, 10, 0], "rotation": 45}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "name": {"type": "string", "description": "Block definition name to insert"},
                    "point": _point3_schema("Insertion point [x, y, z]"),
                    "insertionPoint": _point3_schema("Alias for point"),
                    "basePoint": _point3_schema("Alias for point"),
                    "scale": {"type": "number", "description": "Uniform scale factor (default 1.0)"},
                    "rotation": {"type": "number", "description": "Rotation angle in degrees around Z axis (default 0)"}
                },
                "required": ["name"]
            }
        ),
    Tool(
        name="rhino_block_explode",
        description="Explode a block instance into individual geometry objects. The block definition is preserved. An instance that is locked, hidden or on a locked layer is refused and nothing changes.",
        inputSchema={
            "type": "object",
            "properties": {
                "id": {"type": "string", "description": "Block instance GUID to explode"}
            },
            "required": ["id"]
        }
    ),
    Tool(
        name="rhino_block_delete",
        description="Delete a block definition and optionally all its instances.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Block definition name to delete"},
                "deleteInstances": {"type": "boolean", "description": "Also delete all instances of this block (default true)"}
            },
            "required": ["name"]
        }
    ),
    Tool(
        name="rhino_block_rename",
        description="Rename a block definition.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Current block name"},
                "newName": {"type": "string", "description": "New block name"}
            },
            "required": ["name", "newName"]
        }
    ),
    Tool(
        name="rhino_block_description",
        description="Set or update a block's description and optional URL.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Block name"},
                "description": {"type": "string", "description": "Block description text"},
                "url": {"type": "string", "description": "Optional URL for block documentation"},
                "urlDescription": {"type": "string", "description": "Description of the URL"}
            },
            "required": ["name"]
        }
    ),
    Tool(
        name="rhino_block_info",
        description="Get detailed information about a block definition including geometry, instances, and metadata.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Block name to get info for"}
            },
            "required": ["name"]
        }
    ),
    Tool(
        name="rhino_block_add_objects",
        description="Add objects to an existing block definition.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Block name"},
                "ids": {"type": "array", "items": {"type": "string"}, "description": "Object GUIDs to add to block"},
                "deleteOriginals": {"type": "boolean", "description": "Delete original objects after adding (default true). If one is locked, hidden, on a locked layer or in a reference file, the call is refused and nothing changes: unlock or show it, or send false to keep the originals."}
            },
            "required": ["name", "ids"]
        }
    ),
    Tool(
        name="rhino_block_remove_objects",
        description="Remove objects from a block definition by index.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Block name"},
                "indices": {"type": "array", "items": {"type": "integer"}, "description": "Indices of objects to remove (0-based)"}
            },
            "required": ["name", "indices"]
        }
    ),
    Tool(
        name="rhino_block_replace_geometry",
        description="Replace all geometry in a block definition with new objects.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Block name"},
                "ids": {"type": "array", "items": {"type": "string"}, "description": "Object GUIDs to use as new block geometry"},
                "deleteOriginals": {"type": "boolean", "description": "Delete original objects after replacing (default true). If one is locked, hidden, on a locked layer or in a reference file, the call is refused and nothing changes: unlock or show it, or send false to keep the originals."}
            },
            "required": ["name", "ids"]
        }
    ),
    Tool(
        name="rhino_block_replace_object_geometry",
        description="Replace the geometry of a single object within a block definition by index. The replacement geometry comes from a document-resident object (by GUID). Use rhino_block_objects_detailed to find indices first.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Block definition name"},
                "index": {"type": "integer", "description": "0-based index of the object to replace"},
                "sourceId": {"type": "string", "description": "GUID of document object to use as replacement geometry"},
                "deleteOriginal": {"type": "boolean", "description": "Delete source object after replacement (default true)"}
            },
            "required": ["name", "index", "sourceId"]
        }
    ),
    Tool(
        name="rhino_block_replace_object_geometry_batch",
        description=(
            "Batch replace-object-geometry across one or more block definitions in one call. "
            "Items targeting the same block are coalesced into a single ModifyGeometry call per definition. "
            "Best-effort per-item semantics under one UndoScope. "
            "Cross-item rules (first-occurrence-wins): same (name, index) pair -> later items skipped with duplicate_target; "
            "same sourceId referenced with different effective deleteOriginal values -> later conflicting items skipped with conflicting_delete_flag "
            "(omitted deleteOriginal is treated as true for policy purposes). "
            "Group rebuild failure marks every surviving item in that group as group_modify_failed (no per-item retries). "
            "Response: {routed, skipped, total, deletedSources, errors[]}. "
            "deletedSources is the authoritative audit of GUIDs actually removed from the document; routed is cemented at rebuild success and is not changed by deletion outcomes. "
            "Attribute preservation invariant: only geometry is replaced at target indices; object attributes on all slots are retained unchanged."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "items": {
                    "type": "array",
                    "items": {
                        "type": "object",
                        "properties": {
                            "name": {"type": "string", "description": "Block definition name"},
                            "index": {"type": "integer", "description": "0-based index of the object to replace"},
                            "sourceId": {"type": "string", "description": "GUID of document object to use as replacement geometry"},
                            "deleteOriginal": {"type": "boolean", "description": "Delete source object after replacement (default true)"}
                        },
                        "required": ["name", "index", "sourceId"]
                    },
                    "description": "Array of replace-object-geometry items. Empty array is a valid no-op."
                },
                "redraw": {"type": "boolean", "description": "Redraw viewports after batch (default true)"}
            },
            "required": ["items"]
        }
    ),
    Tool(
        name="rhino_block_transform_object",
        description="Transform (move/rotate/scale) objects within a block definition by index. Coordinates are in definition-local space (relative to the block's insertion point origin). All instances of the block update automatically. Use rhino_block_objects_detailed to find indices first.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Block definition name"},
                "indices": {"type": "array", "items": {"type": "integer"}, "description": "0-based indices of objects to transform"},
                "transform": {"type": "object", "description": "Transform spec: {type, ...params}. move: {type:'move', x, y, z}. rotate: {type:'rotate', angle (degrees), axis:[x,y,z], center:[x,y,z]}. scale: {type:'scale', factor, center:[x,y,z]}. scale3d: {type:'scale3d', x, y, z, center:[x,y,z]}."}
            },
            "required": ["name", "indices", "transform"]
        }
    ),
    Tool(
        name="rhino_block_transform_object_batch",
        description=(
            "Batch transform-object across one or more block definitions in one call. "
            "Each item bundles one transform applied to a set of indices inside one block "
            "(same shape as the single-target). Items targeting the same block are coalesced "
            "into a single ModifyGeometry call per definition. Best-effort per-item semantics "
            "under one UndoScope; the item is the atomic unit. "
            "Cross-item rule (first-occurrence-wins): if any of an item's (name, index) pairs "
            "are already claimed by an earlier item, the whole later item is skipped with "
            "overlapping_indices. No silent composition of transforms on the same slot. "
            "Slot-level geom.Transform failure skips the whole item with item_transform_failed; "
            "siblings in the same group continue. Group-level ModifyGeometry failure marks "
            "every item that committed to that group as group_modify_failed. "
            "Response: {routed, skipped, total, errors[]}. "
            "errors[].indices is always sorted ascending for API stability; overlap subsets in "
            "error messages are likewise ascending. "
            "Attribute preservation invariant: only geometry is modified at target indices; "
            "object attributes on all slots are retained unchanged. "
            "Zero-scale acceptance is loose at parse phase (matches single-target wire behavior); "
            "runtime outcome depends on geom.Transform for the chosen geometry."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "items": {
                    "type": "array",
                    "items": {
                        "type": "object",
                        "properties": {
                            "name": {"type": "string", "description": "Block definition name"},
                            "indices": {"type": "array", "items": {"type": "integer"}, "description": "0-based indices of objects to transform; duplicates silently deduped"},
                            "transform": {"type": "object", "description": "Transform spec: {type, ...params}. Same shape as rhino_block_transform_object (move/rotate/scale/scale3d)."}
                        },
                        "required": ["name", "indices", "transform"]
                    },
                    "description": "Array of transform-object items. Empty array is a valid no-op."
                },
                "redraw": {"type": "boolean", "description": "Redraw viewports after batch (default true)"}
            },
            "required": ["items"]
        }
    ),
    Tool(
        name="rhino_block_set_layers",
        description="Set the layer assignments of objects within a block definition. Use 'layer' to set all objects to one layer, or 'mappings' for per-object control. Mappings override the bulk layer.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Block definition name"},
                "layer": {"type": "string", "description": "Set all objects to this layer (optional)"},
                "mappings": {"type": "array", "items": {
                    "type": "object",
                    "properties": {
                        "index": {"type": "integer", "description": "Object index within block"},
                        "layer": {"type": "string", "description": "Target layer full path"}
                    }, "required": ["index", "layer"]
                }, "description": "Per-object layer assignments by index (optional, overrides 'layer')"}
            },
            "required": ["name"]
        }
    ),
    Tool(
        name="rhino_block_set_layers_batch",
        description="Batch set layer assignments for multiple block definitions in one call.\nEach item routes all objects within a block definition to the specified target layer.\nSingle undo, compact summary response.\n\nExample: {\"items\": [{\"name\": \"Block A\", \"layer\": \"01-ARCHITECTURE::A-GLASS\"}, {\"name\": \"Block B\", \"layer\": \"01-ARCHITECTURE::S-STRUCTURE::S-BEAM\"}]}",
        inputSchema={
            "type": "object",
            "properties": {
                "items": {"type": "array", "items": {
                    "type": "object",
                    "properties": {
                        "name": {"type": "string", "description": "Block definition name"},
                        "layer": {"type": "string", "description": "Target layer full path"}
                    }, "required": ["name", "layer"]
                }, "description": "Array of {name, layer} pairs to route"},
                "redraw": {"type": "boolean", "description": "Redraw viewport after batch (default true). Set false when chaining multiple batches."}
            },
            "required": ["items"]
        }
    ),
    Tool(
        name="rhino_block_set_materials_batch",
        description="Batch set bulk material for multiple block definitions in one call.\nEach item assigns one material to ALL objects within that block definition.\nSingle undo, compact summary response.\n\nExample: {\"items\": [{\"name\": \"Block A\", \"material\": \"Concrete\"}, {\"name\": \"Block B\", \"material\": \"Steel\"}]}",
        inputSchema={
            "type": "object",
            "properties": {
                "items": {"type": "array", "items": {
                    "type": "object",
                    "properties": {
                        "name": {"type": "string", "description": "Block definition name"},
                        "material": {"type": "string", "description": "Target material name (must exist in document)"}
                    }, "required": ["name", "material"]
                }, "description": "Array of {name, material} pairs to assign"},
                "redraw": {"type": "boolean", "description": "Redraw viewport after batch (default true). Set false when chaining multiple batches."}
            },
            "required": ["items"]
        }
    ),
    Tool(
        name="rhino_block_set_object_colors_batch",
        description="Batch set bulk object color for multiple block definitions in one call.\nEach item assigns one RGB color to ALL objects within that block definition.\nSingle undo, compact summary response.\n\nExample: {\"items\": [{\"name\": \"Block A\", \"color\": [255, 0, 0]}, {\"name\": \"Block B\", \"color\": [0, 255, 0]}]}",
        inputSchema={
            "type": "object",
            "properties": {
                "items": {"type": "array", "items": {
                    "type": "object",
                    "properties": {
                        "name": {"type": "string", "description": "Block definition name"},
                        "color": {"type": "array", "items": {"type": "integer"}, "description": "[r, g, b] values 0-255"}
                    }, "required": ["name", "color"]
                }, "description": "Array of {name, color} pairs"},
                "redraw": {"type": "boolean", "description": "Redraw viewport after batch (default true)."}
            },
            "required": ["items"]
        }
    ),
    Tool(
        name="rhino_block_set_object_user_strings_batch",
        description="Batch stamp user strings on all objects within multiple block definitions.\nEach item applies its key/value map to every object in that block (useful for tagging Revit family/type).\nSingle undo, compact summary response.\n\nExample: {\"items\": [{\"name\": \"Block A\", \"userStrings\": {\"category\": \"structural\", \"family\": \"W-Beam\"}}]}",
        inputSchema={
            "type": "object",
            "properties": {
                "items": {"type": "array", "items": {
                    "type": "object",
                    "properties": {
                        "name": {"type": "string", "description": "Block definition name"},
                        "userStrings": {"type": "object", "description": "Key/value map of user strings to stamp on every object"}
                    }, "required": ["name", "userStrings"]
                }, "description": "Array of {name, userStrings} pairs"},
                "redraw": {"type": "boolean", "description": "Redraw viewport after batch (default true)."}
            },
            "required": ["items"]
        }
    ),
    Tool(
        name="rhino_block_set_object_names_batch",
        description="Batch set object name on all objects within multiple block definitions in one call.\nEach item assigns one name to ALL objects within that block (useful for tagging Revit family/type).\nSingle undo, compact summary response.\n\nExample: {\"items\": [{\"name\": \"Rectangular_Mullion_6x2\", \"objectName\": \"W-BEAM-01\"}]}",
        inputSchema={
            "type": "object",
            "properties": {
                "items": {"type": "array", "items": {
                    "type": "object",
                    "properties": {
                        "name": {"type": "string", "description": "Block definition name"},
                        "objectName": {"type": "string", "description": "Object name to assign to every object in the block"}
                    }, "required": ["name", "objectName"]
                }, "description": "Array of {name, objectName} pairs"},
                "redraw": {"type": "boolean", "description": "Redraw viewport after batch (default true)."}
            },
            "required": ["items"]
        }
    ),
    Tool(
        name="rhino_block_set_materials",
        description="Set the material assignments of objects within a block definition. Use 'material' to set all objects to one material, or 'mappings' for per-object control. Mappings override the bulk material. Materials must exist in the document first (use rhino_material_ops to create them).",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Block definition name"},
                "material": {"type": "string", "description": "Set all objects to this material (optional)"},
                "mappings": {"type": "array", "items": {
                    "type": "object",
                    "properties": {
                        "index": {"type": "integer", "description": "Object index within block"},
                        "material": {"type": "string", "description": "Material name"}
                    }, "required": ["index", "material"]
                }, "description": "Per-object material assignments by index (optional, overrides 'material')"}
            },
            "required": ["name"]
        }
    ),
    Tool(
        name="rhino_block_set_instance_properties",
        description="Set properties on specific block instances. Supports name, layer, color, material, and userStrings. All property fields are optional — only provided ones are changed.",
        inputSchema={
            "type": "object",
            "properties": {
                "id": {"type": "string", "description": "Single instance GUID"},
                "ids": {"type": "array", "items": {"type": "string"}, "description": "Multiple instance GUIDs"},
                "name": {"type": "string", "description": "Set instance name"},
                "layer": {"type": "string", "description": "Set instance layer"},
                "color": {"type": "array", "items": {"type": "integer"}, "description": "Set instance color [r, g, b]"},
                "material": {"type": "string", "description": "Set instance material name"},
                "userStrings": {"type": "object", "description": "Key-value pairs to set as user strings"}
            },
            "required": []
        }
    ),
    Tool(
        name="rhino_block_set_instance_visibility",
        description="Hide or show block instances.",
        inputSchema={
            "type": "object",
            "properties": {
                "id": {"type": "string", "description": "Single instance GUID"},
                "ids": {"type": "array", "items": {"type": "string"}, "description": "Multiple instance GUIDs"},
                "visible": {"type": "boolean", "description": "true to show, false to hide"}
            },
            "required": ["visible"]
        }
    ),
    Tool(
        name="rhino_block_transform_instance",
        description="Apply INCREMENTAL transforms to an existing block instance. Transforms compound on the instance's existing transform. Supports move, rotate (Z-axis degrees), scale (uniform or [sx,sy,sz]), and mirror. All transform fields optional, applied in order: scale → rotate → move → mirror. An instance that is locked, hidden or on a locked layer is refused and nothing changes.",
        inputSchema={
            "type": "object",
            "properties": {
                "id": {"type": "string", "description": "Instance GUID to transform"},
                "move": {"type": "array", "items": {"type": "number"}, "description": "Translation [dx, dy, dz]"},
                "rotate": {"type": "number", "description": "Rotation in degrees around Z axis at instance pivot"},
                "scale": {"description": "Uniform number or [sx, sy, sz] array"},
                "mirror": {"type": "object", "properties": {
                    "normal": {"type": "array", "items": {"type": "number"}, "description": "Mirror plane normal [x, y, z]"},
                    "origin": {"type": "array", "items": {"type": "number"}, "description": "Mirror plane origin [x, y, z]"}
                }, "description": "Mirror across a plane"}
            },
            "required": ["id"]
        }
    ),
    Tool(
        name="rhino_block_transform_instance_batch",
        description=(
            "Batch apply INCREMENTAL transforms to many block instances in one call. "
            "Each item specifies an instance GUID and any subset of {move, rotate, scale, mirror}. "
            "Per-item composition order matches single-target: scale → rotate → move → mirror, "
            "pivoted at the instance's current position. Single UndoScope wraps the whole batch.\n\n"
            "Best-effort semantics: a malformed item is skipped with a structured error record; "
            "batch continues. Error codes: invalid_id, not_found, not_instance, invalid_move, "
            "invalid_rotate, invalid_scale, invalid_mirror, no_ops, transform_failed, exception.\n\n"
            "Duplicate-GUID behavior: GUIDs are preserved across instance transforms (verified live). "
            "Repeating the same GUID in items[] causes transforms to accumulate — e.g. move [10,0,0] "
            "twice produces a net +20 on X. Pivot is re-read between items.\n\n"
            "Returns compact summary {routed, skipped, total, errors[]}. Position readback not included."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "items": {
                    "type": "array",
                    "description": "Per-instance transform items",
                    "items": {
                        "type": "object",
                        "properties": {
                            "id": {"type": "string", "description": "Instance GUID to transform"},
                            "move": {"type": "array", "items": {"type": "number"}, "description": "Translation [dx, dy, dz]"},
                            "rotate": {"type": "number", "description": "Rotation in degrees around Z axis at instance pivot"},
                            "scale": {"description": "Uniform number or [sx, sy, sz] array"},
                            "mirror": {"type": "object", "properties": {
                                "normal": {"type": "array", "items": {"type": "number"}},
                                "origin": {"type": "array", "items": {"type": "number"}}
                            }, "description": "Mirror across a plane"}
                        },
                        "required": ["id"]
                    }
                },
                "redraw": {"type": "boolean", "description": "Redraw viewport after batch (default true). Set false when chaining multiple batches."}
            },
            "required": ["items"]
        }
    ),
        Tool(
            name="rhino_block_array_instances",
            description="""Create a linear or circular array of block instances.

Linear: {"name": "Block", "count": 5, "direction": [10, 0, 0], "basePoint": [0, 0, 0]}
Circular: {"name": "Block", "count": 8, "center": [0, 0, 0], "radius": 10}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "name": {"type": "string", "description": "Block definition name"},
                    "count": {"type": "integer", "description": "Number of instances to create"},
                    "direction": {"type": "array", "items": {"type": "number"}, "description": "Linear: spacing vector [dx, dy, dz]"},
                    "basePoint": {"type": "array", "items": {"type": "number"}, "description": "Linear: start point [x, y, z] (default origin)"},
                    "center": {"type": "array", "items": {"type": "number"}, "description": "Circular: center point [x, y, z]"},
                    "radius": {"type": "number", "description": "Circular: radius"},
                    "startAngle": {"type": "number", "description": "Circular: start angle in degrees (default 0)"},
                    "endAngle": {"type": "number", "description": "Circular: end angle in degrees (default 360)"},
                    "scale": {"type": "number", "description": "Uniform scale for all instances (default 1.0)"}
                },
                "required": ["name", "count"]
            }
        ),
    Tool(
        name="rhino_block_distribute_along_curve",
        description=(
            "Distribute block instances along a curve. Methods: fill (even/random "
            "sampling over the full curve length), fixedSpacing (constant spacing "
            "with optional spacingVariation jitter), fixedCount (N copies at fixed "
            "spacing with start/center/end placement). Supports seeded randomness "
            "for deterministic replay, frame-aligned orientation with upright guard, "
            "optional random yaw and random uniform-scale range. Atomic mode: one "
            "undo record plus server-side rollback on mid-loop failure. Plural "
            "creator cardinality. Natural-language triggers: distribute/scatter/"
            "array/place/populate blocks along curve/path/road.\n\n"
            "Attribute composition is out of scope — chain "
            "rhino_block_set_instance_properties / "
            "rhino_block_set_instance_visibility against the returned instanceIds "
            "to set layer, color, or visibility."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "curveId": {
                    "type": "string",
                    "description": "GUID of the curve to distribute along",
                },
                "blockNames": {
                    "type": "array",
                    "items": {"type": "string", "minLength": 1},
                    "description": "Pool of block definition names. One is picked at random per sample. Missing names are removed from the pool and reported in warnings; empty pool after resolution returns empty_pool.",
                    "minItems": 1,
                },
                "method": {
                    "type": "string",
                    "enum": ["fill", "fixedSpacing", "fixedCount"],
                    "description": "Distribution method.",
                },
                "count": {
                    "type": "integer",
                    "description": "Required for method=fill and method=fixedCount. >= 1. Rejected for method=fixedSpacing.",
                },
                "spacing": {
                    "type": "number",
                    "description": "Required for method=fixedSpacing and method=fixedCount. > 0. Rejected for method=fill.",
                },
                "spacingVariation": {
                    "type": "number",
                    "description": "Optional, only valid with method=fixedSpacing. >= 0 and < spacing. Adds uniform jitter per step.",
                },
                "distribution": {
                    "type": "string",
                    "enum": ["even", "random"],
                    "description": "Only valid with method=fill. Default 'even'.",
                },
                "placement": {
                    "type": "string",
                    "enum": ["start", "center", "end"],
                    "description": "Only valid with method=fixedCount. Default 'start'.",
                },
                "orientation": {
                    "type": "string",
                    "enum": ["followCurve", "world"],
                    "description": "Align instances to the curve tangent (followCurve) or keep world axes (world). Default 'followCurve'.",
                },
                "keepUpright": {
                    "type": "boolean",
                    "description": "Only valid with orientation='followCurve'. Projects tangent to the world XY plane so instances stay upright even on 3D curves. Rejected with orientation='world'. Default true.",
                },
                "rotationMode": {
                    "type": "string",
                    "enum": ["none", "random"],
                    "description": "Apply a uniform random yaw around world Z through each placement point. Default 'none'.",
                },
                "scaleMode": {
                    "type": "string",
                    "enum": ["fixed", "randomRange"],
                    "description": "Uniform scale from each placement point. Default 'fixed'.",
                },
                "minScale": {
                    "type": "number",
                    "description": "Required with scaleMode='randomRange'. > 0.",
                },
                "maxScale": {
                    "type": "number",
                    "description": "Required with scaleMode='randomRange'. >= minScale.",
                },
                "seed": {
                    "type": "integer",
                    "description": "Optional RNG seed for reproducible randomness. If omitted the handler generates one and echoes it as seedUsed.",
                },
            },
            "required": ["curveId", "blockNames", "method"],
        },
    ),
    Tool(
        name="rhino_block_set_object_colors",
        description="Set colors of objects within a block definition. Use 'color' for bulk or 'mappings' for per-object control.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Block definition name"},
                "color": {"type": "array", "items": {"type": "integer"}, "description": "Set all objects to this color [r, g, b]"},
                "mappings": {"type": "array", "items": {
                    "type": "object",
                    "properties": {
                        "index": {"type": "integer", "description": "Object index"},
                        "color": {"type": "array", "items": {"type": "integer"}, "description": "[r, g, b]"}
                    }, "required": ["index", "color"]
                }, "description": "Per-object color assignments"}
            },
            "required": ["name"]
        }
    ),
    Tool(
        name="rhino_block_set_object_names",
        description="Set names of objects within a block definition.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Block definition name"},
                "mappings": {"type": "array", "items": {
                    "type": "object",
                    "properties": {
                        "index": {"type": "integer", "description": "Object index"},
                        "objectName": {"type": "string", "description": "Name for this object"}
                    }, "required": ["index", "objectName"]
                }, "description": "Per-object name assignments"}
            },
            "required": ["name", "mappings"]
        }
    ),
    Tool(
        name="rhino_block_set_object_user_strings",
        description="Set user strings (custom metadata) on objects within a block definition. Use 'userStrings' for bulk or 'mappings' for per-object.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Block definition name"},
                "userStrings": {"type": "object", "description": "Key-value pairs applied to ALL objects"},
                "mappings": {"type": "array", "items": {
                    "type": "object",
                    "properties": {
                        "index": {"type": "integer", "description": "Object index"},
                        "userStrings": {"type": "object", "description": "Key-value pairs for this object"}
                    }, "required": ["index", "userStrings"]
                }, "description": "Per-object user string assignments"}
            },
            "required": ["name"]
        }
    ),
        Tool(
            name="rhino_block_user_strings",
            description="""Get, set, or delete user strings on a block definition.

Actions: 'get' (default), 'set' (requires userStrings object), 'delete' (requires keys array).
Stored in document string table under 'RookBlock::{blockName}' section.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "name": {"type": "string", "description": "Block definition name"},
                    "action": {"type": "string", "enum": ["get", "set", "delete"], "description": "Action to perform (default 'get')"},
                    "userStrings": {"type": "object", "description": "Key-value pairs to set (for 'set' action)"},
                    "keys": {"type": "array", "items": {"type": "string"}, "description": "Keys to delete (for 'delete' action)"}
                },
                "required": ["name"]
            }
        ),
    Tool(
        name="rhino_block_find_instances",
        description="Find block instances matching criteria. All filters optional: block name, layer, name pattern (with * wildcards), bounding box region. The region matches an instance when the box of its visible geometry meets it. bboxInexactObjects lists instances near the region that have no exact box, with the reason: one whose box is loose may be listed as a match without touching the region, and one without a box or with part of it unread may be missing from the matches.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Block definition name (optional — searches all if omitted)"},
                "layer": {"type": "string", "description": "Filter by instance layer"},
                "namePattern": {"type": "string", "description": "Filter by instance name (supports * wildcards)"},
                "bbox": {"type": "object", "properties": {
                    "min": {"type": "array", "items": {"type": "number"}, "description": "[x, y, z]"},
                    "max": {"type": "array", "items": {"type": "number"}, "description": "[x, y, z]"}
                }, "description": "Filter by bounding box region"}
            },
            "required": []
        }
    ),
    Tool(
        name="rhino_block_objects_detailed",
        description="Get full attribute details for all objects in a block definition. Returns name, layer, color, material, user strings, bounding box, and visibility per object. bbox is in the definition's own coordinates and fits the visible geometry; bboxMethod says how it was read, as in rhino_measure_bbox. The definition's own bbox counts members on a turned-off layer too. bboxInexactCount and bboxInexactObjects (first 20: id, bboxMethod) appear only when the definition's own bbox includes objects without an exact box: loose_fallback can make it too large, unavailable leaves the object out, incomplete leaves out part of a nested block (bboxIssue says which), and missing marks a member (by index) that could not be read and is not in objects or objectCount either. Each object also carries mode (always instanceDefinition here: a definition's members are not model objects and cannot be hidden, locked, selected or deleted one by one), layerVisible (false when the member's layer is turned off, in which case it is not drawn in the block's instances) and layerLocked. Optionally includes typed geometry detail (face counts, edge counts, curve lengths, etc.).",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Block definition name"},
                "geometry": {"type": "boolean", "description": "Include typed geometry detail per object (default false)"}
            },
            "required": ["name"]
        }
    ),
        Tool(
            name="rhino_block_instances",
            description="""Get all instances of a block definition.

Returns instance details including ID, insertion point, scale, rotation, and layer.

Examples:
- Get instances: {"name": "MyBlock"}
- With nested depth: {"name": "MyBlock", "depth": 1}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "name": {"type": "string", "description": "Block definition name"},
                    "depth": {"type": "integer", "description": "Nesting depth to search (0 = top-level only, default 0)"}
                },
                "required": ["name"]
            }
        ),
    Tool(
        name="rhino_block_replace_instance",
        description="Replace a block instance with a different block definition. Required: newBlockName, one of (instanceId|id). An instance that is locked, hidden or on a locked layer is refused and nothing changes.",
        inputSchema={
            "type": "object",
            "properties": {
                "instanceId": {"type": "string", "description": "Block instance GUID to replace"},
                "id": {"type": "string", "description": "Alias for instanceId"},
                "newBlockName": {"type": "string", "description": "Name of block definition to use instead"}
            },
            "required": ["newBlockName"]
        }
    ),
    Tool(
        name="rhino_block_replace_instance_batch",
        description=(
            "Batch replace block instances with different block definitions in one call. "
            "Each item is {id, newBlockName}. "
            "Best-effort semantics: malformed or unresolved items are skipped with "
            "structured error records and the batch continues. "
            "MCP schema validates redraw/item types up front; native guards remain for direct HTTP callers. "
            "Uses one undo scope and returns {routed, skipped, total, errors[]} with errors always present. "
            "If replacement creation fails, the handler attempts to restore the original instance before reporting replace_failed; "
            "that error includes restored=true/false so callers can distinguish clean rollback from undo-required recovery. "
            "An instance that Rhino will not delete is left as it is with error locked (also: on a locked layer), "
            "hidden or not_deletable (in a reference file). "
            "Duplicate GUIDs are not auto-remapped: once an item replaces an instance, "
            "later items targeting the original GUID usually hit not_found."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "items": {
                    "type": "array",
                    "description": "Per-instance replacement requests",
                    "items": {
                        "type": "object",
                        "properties": {
                            "id": {"type": "string", "description": "Block instance GUID to replace"},
                            "newBlockName": {"type": "string", "description": "Target block definition name"},
                        },
                        "required": ["id", "newBlockName"],
                    },
                },
                "redraw": {"type": "boolean", "description": "Redraw views after the batch (default true)"},
            },
            "required": ["items"]
        }
    ),
    Tool(
        name="rhino_block_reset_scale",
        description="Reset a block instance's scale to uniform 1,1,1.",
        inputSchema={
            "type": "object",
            "properties": {
                "id": {"type": "string", "description": "Block instance GUID"},
                "mode": {"type": "string", "description": "Reset mode: 'uniform' or 'automatic' (default 'uniform')"}
            },
            "required": ["id"]
        }
    ),
    Tool(
        name="rhino_block_reset_scale_batch",
        description=(
            "Batch variant of rhino_block_reset_scale. Resets multiple "
            "block instances' scales to 1,1,1 in a single UndoScope. "
            "Per-element best-effort: malformed UUIDs, unknown ids, and "
            "non-instance objects produce per-element error records "
            "without aborting the batch. GUIDs are preserved across "
            "the delete+recreate — `oldInstanceId == newInstanceId` "
            "for every successful entry, matching the single-instance "
            "route and the broader batch-family contract. Duplicate "
            "ids in the request process twice (second occurrence "
            "resets the recreated instance again). Empty `ids: []` is "
            "an idempotent success no-op (deliberate fork from the "
            "ParseInstanceIds family's empty-input rejection). "
            "Response: {modifiedCount, instances: [...]} with "
            "request-order preserved; per-element `error` codes: "
            "invalid_id / not_found / not_instance / recreate_failed."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "ids": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Array of block instance GUIDs to reset. Empty array is an idempotent no-op. Non-string or malformed UUID elements produce per-element invalid_id records without aborting the batch.",
                },
            },
            "required": ["ids"],
        },
    ),
    Tool(
        name="rhino_block_link",
        description="Create a block from an external .3dm file. Rhino loads the file, as at a refresh: every kind of object, hidden ones included, with its layers and nested blocks, converted to the document's units. A file with only lights is refused. When it fails, nothing is added.",
        inputSchema={
            "type": "object",
            "properties": {
                "path": {"type": "string", "description": "Path to external file (.3dm)"},
                "name": {"type": "string", "description": "Block definition name"},
                "updateType": {"type": "string", "description": "Link type: 'static', 'linked', or 'linkedAndEmbedded' (default 'linked')"},
                "insertionPoint": _point3_schema("Where the minimum corner of the file's geometry goes, [x, y, z]. No instance is placed without it. The origin of the definition is the file's model base point (normally its origin), and that is the point rhino_block_insert places")
            },
            "required": ["path", "name"]
        }
    ),
    Tool(
        name="rhino_block_refresh",
        description=(
            "Refresh a linked block from its source file. If the file is missing, is not a readable .3dm or "
            "cannot be loaded, the call fails and the block is left as it was. "
            "Rhino can still ask in its own window and waits for an answer: import options for a file that is "
            "not a .3dm (such as DWG, OBJ or STEP), or a message about a damaged file linked inside the source file."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Linked block name to refresh"}
            },
            "required": ["name"]
        }
    ),
    Tool(
        name="rhino_block_unlink",
        description="Convert a linked block to an embedded block, breaking the link to external file.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Linked block name to unlink"}
            },
            "required": ["name"]
        }
    ),
    Tool(
        name="rhino_block_purge",
        description="""Delete every block definition that no instance in the document shows, neither on its own nor inside another block.

Hidden, locked and layout instances count as use. A block that is only used inside unused blocks goes together with them. Rhino refuses to delete blocks of an attached worksession file, and in Rhino 8 some blocks nested in a linked file; those stay.
purgedNames and purgedCount list what Rhino deleted; remainingCount is what is left. One undo brings all of them back, unless undo is off.""",
        inputSchema={
            "type": "object",
            "properties": {
                "unused": {"type": "boolean", "description": "Purge unused blocks (default true). With false nothing is purged"},
                "deleted": {"type": "boolean", "description": "Accepted, but has no effect"}
            },
            "required": []
        }
    ),
    Tool(
        name="rhino_block_duplicate",
        description="Duplicate a block definition with a new name.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Source block name"},
                "newName": {"type": "string", "description": "New block name"}
            },
            "required": ["name", "newName"]
        }
    ),
    Tool(
        name="rhino_block_nested",
        description="Get the nested block hierarchy for a block definition.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Block name to get hierarchy for"}
            },
            "required": ["name"]
        }
    ),
        Tool(
            name="rhino_block_compare",
            description="""Bulk geometric comparison of block definitions. Returns shape metrics,
type histograms, area/volume, and nested instance data for each definition.
Partial success is normal — unknown names appear in errors[], the call succeeds
if at least one definition resolves.
Metrics and shapeClass come from each definition's bbox. bboxInexactCount and bboxInexactObjects
(first 20: id, bboxMethod) appear only when the bbox includes objects without an exact box:
loose_fallback can make it too large, unavailable leaves the object out, incomplete leaves out
part of a nested block (bboxIssue says which), and missing marks a member (by index) that could
not be read. bboxSampled is as in rhino_measure_bbox. Members on a turned-off layer count, though Rhino does
not draw them.

Example: {"names": ["RAILING WEST", "RAILING WEST 2", "RAILING EAST"]}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "names": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Block definition names to compare"
                    },
                    "includeNestedOriginalIds": {
                        "type": "boolean",
                        "description": "Include full nested original-object-id arrays (default false)"
                    }
                },
                "required": ["names"]
            }
        ),
        Tool(
            name="rhino_block_merge",
            description="""Merge block definitions by repointing all instances of source definitions
to a single target definition. Supports dry-run mode for review before mutation.

The model looks identical after merge only if source and target have the same geometry and base point: each instance keeps its transform and shows the target.
Does NOT purge source definitions — call rhino_block_purge separately.
purgeable says for each source whether that purge would then delete it. It is false for a source still used inside a placed block: merge only repoints instances placed in the document, not those inside other blocks. In Rhino 8 it can be true for a block deep inside a linked file, which Rhino then keeps.
Execute mode is single-undo recoverable, not transactional.
Locked and hidden instances are replaced too; they keep their layer and stay locked or hidden.
A source with instances in a reference file is not merged: errors gets reference_instances, or the call fails and says so when no other source is left.

Example dry run: {"target": "RAILING WEST", "sources": ["RAILING WEST 2"], "dryRun": true}
Example execute: {"target": "RAILING WEST", "sources": ["RAILING WEST 2"], "dryRun": false}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "target": {"type": "string", "description": "Canonical block definition name (must exist)"},
                    "sources": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Definitions to merge into target"
                    },
                    "dryRun": {"type": "boolean", "description": "When true (default), only report counts without mutating"},
                    "verbose": {"type": "boolean", "description": "When true, include per-source instance ID lists"}
                },
                "required": ["target", "sources"]
            }
        ),
        Tool(
            name="rhino_block_rebase",
            description="""Rebase block definition geometry in local space while compensating
all instances so the model does not move in world space. Defaults to dry-run.
Instances, locked and hidden ones included, keep their ids, selection, groups,
texture mapping and history. Objects inside the definition get new ids.
selectionNotRestoredCount and selectionNotRestoredIds (first 20) appear only when
the selection of an instance is not as it was; the rebase itself is still good.
If a step fails, the change is undone; the error states in `restored` whether the
document is as it was. Refused, unchanged, while undo is off or a command runs.

Use this to normalize Revit-exported blocks with baked absolute offsets
(for example per-floor Z embedded in the definition geometry).
Blocks used as nested refs inside other definitions are rejected for now, and so
are definitions that hold nested blocks, SubDs, text or other types it cannot
rewrite, dry run included.
A definition with an object that has no exact bounding box is refused, dry run
included, because its anchor would be a guess; the error names the objects.
bboxSampled, as in rhino_measure_bbox, is stated but not refused.

Example dry run: {"name": "PARTITION WALL 01", "anchor": "bbox_min", "axes": ["z"], "dryRun": true}
Example execute: {"name": "PARTITION WALL 01", "anchor": "bbox_min", "axes": ["z"], "dryRun": false}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "name": {"type": "string", "description": "Block definition name to rebase"},
                    "anchor": {
                        "type": "string",
                        "enum": ["bbox_min", "bbox_center", "bbox_max"],
                        "description": "Definition-space reference point used to compute the rebase translation (default bbox_min)"
                    },
                    "targetPoint": {
                        "type": "array",
                        "items": {"type": "number"},
                        "minItems": 3,
                        "maxItems": 3,
                        "description": "Target point [x, y, z] for the chosen anchor (default [0,0,0])"
                    },
                    "axes": {
                        "type": "array",
                        "items": {"type": "string", "enum": ["x", "y", "z"]},
                        "description": "Axes to rebase (default [\"x\", \"y\", \"z\"])"
                    },
                    "dryRun": {"type": "boolean", "description": "When true (default), only report the translation without mutating"},
                    "verbose": {"type": "boolean", "description": "When true, list the compensated instances on execute, as recreatedInstances; oldId and newId are the same, because instances keep their ids"}
                },
                "required": ["name"]
            }
        ),
        Tool(
            name="rhino_block_rebase_recursive",
            description="""Rebase a leaf block definition and compensate direct parent definitions
that reference it as a nested block. Also compensates any direct document
instances of the leaf. Defaults to dry-run.
Those instances, locked and hidden ones included, keep their ids, selection, groups,
texture mapping and history. Objects inside the rewritten definitions get new ids.
selectionNotRestoredCount and selectionNotRestoredIds (first 20) appear only when
the selection of an instance is not as it was; the rebase itself is still good.
If a step fails, the change is undone; the error states in `restored` whether the
document is as it was. Refused, unchanged, while undo is off or a command runs.
A leaf or parent that holds SubDs, text or other types it cannot rewrite is refused,
dry run included.

Use this for nested Revit-exported blocks where the leaf definition has
baked absolute offsets and exists only (or also) as ON_InstanceRef objects
inside parent definitions. The leaf must have at least one parent definition.
A leaf with an object that has no exact bounding box is refused, dry run
included, because its anchor would be a guess; the error names the objects.
bboxSampled, as in rhino_measure_bbox, is stated but not refused.
Nested blocks with nothing in them do not affect the anchor.

Dry-run returns the full mutation plan with planHash. Execute requires
expectedPlanHash from the dry-run to guard against stale state.

Example dry run: {"name": "InstanceDefinition 413", "anchor": "bbox_min", "axes": ["z"], "dryRun": true}
Example execute: {"name": "InstanceDefinition 413", "anchor": "bbox_min", "axes": ["z"], "dryRun": false, "expectedPlanHash": "a7f3b2c1..."}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "name": {"type": "string", "description": "Leaf block definition name to rebase (must have at least one parent definition)"},
                    "anchor": {
                        "type": "string",
                        "enum": ["bbox_min", "bbox_center", "bbox_max"],
                        "description": "Definition-space reference point for the rebase translation (default bbox_min)"
                    },
                    "targetPoint": {
                        "type": "array",
                        "items": {"type": "number"},
                        "minItems": 3,
                        "maxItems": 3,
                        "description": "Target point [x, y, z] for the chosen anchor (default [0,0,0])"
                    },
                    "axes": {
                        "type": "array",
                        "items": {"type": "string", "enum": ["x", "y", "z"]},
                        "description": "Axes to rebase (default [\"x\", \"y\", \"z\"])"
                    },
                    "dryRun": {"type": "boolean", "description": "When true (default), return the mutation plan without executing"},
                    "expectedPlanHash": {"type": "string", "description": "Required on execute (dryRun=false). Must match the planHash from dry-run."},
                    "verbose": {"type": "boolean", "description": "When true, include leafRefObjectIndices per parent in output"}
                },
                "required": ["name"]
            }
        ),
    Tool(
        name="rhino_text",
        description="Create a text annotation.",
        inputSchema={
            "type": "object",
            "properties": {
                "type": {"type": "string", "const": "TEXT"},
                "text": {"type": "string", "description": "Text content"},
                "point": _point3_schema("Location [x, y, z]"),
                "height": {"type": "number", "description": "Text height"},
                "font": {"type": "string", "description": "Font name (optional)"},
                "bold": {"type": "boolean", "description": "Bold text (optional)"},
                "italic": {"type": "boolean", "description": "Italic text (optional)"},
                "name": {"type": "string", "description": "Object name"},
                "layer": {"type": "string", "description": "Layer path"}
            },
            "required": ["text", "point", "height"]
        }
    ),
        Tool(
            name="rhino_dimension",
            description="""Create dimension annotations.

Types:
- LINEAR: {"type": "DIMENSION_LINEAR", "start": [0,0,0], "end": [10,0,0], "offset": 2}
- RADIUS: {"type": "DIMENSION_RADIUS", "curveId": "guid", "anglePoint": [5,0,0]}
- ANGLE: {"type": "DIMENSION_ANGLE", "center": [0,0,0], "start": [10,0,0], "end": [0,10,0], "dimLocation": [7,7,0]}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "type": {"type": "string", "description": "Dimension type: DIMENSION_LINEAR, DIMENSION_ALIGNED, DIMENSION_RADIUS, DIMENSION_DIAMETER, DIMENSION_ANGLE"},
                    "start": _point3_schema("Start point for linear dimensions"),
                    "end": _point3_schema("End point for linear dimensions"),
                    "offset": {"type": "number", "description": "Dimension line offset distance"},
                    "curveId": {"type": "string", "description": "Curve GUID for radius/diameter dimensions"},
                    "anglePoint": _point3_schema("Point on curve for radius/diameter"),
                    "center": _point3_schema("Center point for angle dimensions"),
                    "dimLocation": _point3_schema("Dimension arc location for angle dimensions"),
                    "name": {"type": "string", "description": "Object name"},
                    "layer": {"type": "string", "description": "Layer path"}
                },
                "required": ["type"]
            }
        ),
        Tool(
            name="rhino_document_ops",
            description="""Perform document operations using an action parameter. The operation alias is also accepted.

Available actions:
- open: Open an existing .3dm file (requires 'path' parameter). Returns document name, units, object count. Refused with errorCode 'unsaved_changes' when the current document has unsaved changes, also when it is the same file. A .3dm file or a backup of one (.3dmbak, .3dm.bak) is checked first and refused, with the current document kept, for 'not_a_rhino_file', 'file_damaged' (incomplete), 'newer_rhino_file' (saved by a newer Rhino) or 'file_not_readable' (in use, no permission, or its drive stopped answering). Damage inside the geometry only shows while Rhino reads it: then 'open_failed', and the current document may have been replaced by an empty one; 'error' says which. A 'warning' means the file opened although part of it, other than the objects, is missing or damaged.
- new: Create a new blank document. Refused in the same way.
- save: Save the document to a file (requires 'path' parameter, optional 'small': true for SaveSmall without render meshes)
- save_copy: Write the active document to a target path WITHOUT retargeting the document, changing its modified flag, or touching its undo stack (requires 'path'). Includes render meshes.
- undo: Undo the last operation
- redo: Redo the last undone operation
- set_units: Set document units (requires 'units' parameter: 'Millimeters', 'Centimeters', 'Meters', 'Inches', 'Feet', etc.)

Examples:
- Open: {"action": "open", "path": "C:/path/to/file.3dm"}
- Open (alias): {"operation": "open", "path": "C:/path/to/file.3dm"}
- New: {"action": "new"}
- Save: {"action": "save", "path": "/path/to/file.3dm"}
- SaveSmall: {"action": "save", "path": "/path/to/file.3dm", "small": true}
- Undo: {"action": "undo"}
- Redo: {"action": "redo"}
- Set units: {"action": "set_units", "units": "Meters"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "action": {
                        "type": "string",
                        "enum": ["open", "new", "save", "save_copy", "undo", "redo", "set_units"],
                        "description": "The document operation to perform"
                    },
                    "operation": {
                        "type": "string",
                        "enum": ["open", "new", "save", "save_copy", "undo", "redo", "set_units"],
                        "description": "Alias for action"
                    },
                    "path": {
                        "type": "string",
                        "description": "File path for open or save actions"
                    },
                    "units": {
                        "type": "string",
                        "description": "Unit system for set_units action (Millimeters, Centimeters, Meters, Inches, Feet, etc.)"
                    },
                    "small": {
                        "type": "boolean",
                        "description": "When true with save action, saves without render meshes (SaveSmall)"
                    }
                },
                "required": []
            }
        ),
        Tool(
            name="rhino_curve_ops",
            description="""Perform curve operations using an action parameter.

Available actions:
- join: Join curves together (requires 'ids' parameter with array of curve GUIDs)
- explode: Explode a polycurve into segments (requires 'id' parameter)
- divide: Divide curve into points (requires 'id' and 'count' parameters)
- extend: Extend a curve (requires 'id', 'end' (0 or 1), and 'length' parameters)
- trim: Trim a curve to a normalized sub-domain (requires 'id', 't0', and 't1'; legacy 'parameter' maps to t0=0, t1=parameter)
- split: Split curve at parameter (requires 'id' and 'parameter' parameters)
- rebuild: Rebuild curve (requires 'id', optional 'degree' and 'pointCount' parameters)
- fillet: Fillet two curves (requires 'id1', 'id2', and 'radius' parameters)

Examples:
- Join: {"action": "join", "ids": ["guid1", "guid2"]}
- Explode: {"action": "explode", "id": "guid"}
- Divide: {"action": "divide", "id": "guid", "count": 10}
- Extend: {"action": "extend", "id": "guid", "end": 0, "length": 5.0}
- Trim: {"action": "trim", "id": "guid", "t0": 0.0, "t1": 0.5}
- Split: {"action": "split", "id": "guid", "parameter": 0.5}
- Rebuild: {"action": "rebuild", "id": "guid", "degree": 3, "pointCount": 20}
- Fillet: {"action": "fillet", "id1": "guid1", "id2": "guid2", "radius": 2.0}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "action": {
                        "type": "string",
                        "enum": ["join", "explode", "divide", "extend", "trim", "split", "rebuild", "fillet"],
                        "description": "The curve operation to perform"
                    },
                    "id": {
                        "type": "string",
                        "description": "Curve GUID (for single-curve operations)"
                    },
                    "ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Array of curve GUIDs (for join operation)"
                    },
                    "id1": {
                        "type": "string",
                        "description": "First curve GUID (for fillet operation)"
                    },
                    "id2": {
                        "type": "string",
                        "description": "Second curve GUID (for fillet operation)"
                    },
                    "count": {
                        "type": "integer",
                        "description": "Number of division points (for divide operation)"
                    },
                    "end": {
                        "type": "integer",
                        "description": "Which end to extend: 0 = start, 1 = end (for extend operation)"
                    },
                    "length": {
                        "type": "number",
                        "description": "Extension length (for extend operation)"
                    },
                    "parameter": {
                        "type": "number",
                        "description": "Legacy trim end parameter, or split parameter"
                    },
                    "t0": {
                        "type": "number",
                        "description": "Trim start parameter normalized 0-1"
                    },
                    "t1": {
                        "type": "number",
                        "description": "Trim end parameter normalized 0-1"
                    },
                    "degree": {
                        "type": "integer",
                        "description": "Curve degree (for rebuild operation)"
                    },
                    "pointCount": {
                        "type": "integer",
                        "description": "Number of control points (for rebuild operation)"
                    },
                    "radius": {
                        "type": "number",
                        "description": "Fillet radius (for fillet operation)"
                    }
                },
                "required": ["action"]
            }
        ),
        Tool(
            name="rhino_material_ops",
            description="""Perform material operations using an action parameter.

Available actions:
- list: List all materials in the document
- create: Create a new material (requires 'name' and 'color' parameters)
- delete: Delete a material (requires 'name' parameter)
- assign: Assign material to objects (requires 'name' and 'id' or 'ids' parameters)

Examples:
- List: {"action": "list"}
- Create: {"action": "create", "name": "MyMaterial", "color": [255, 0, 0]}
- Delete: {"action": "delete", "name": "MyMaterial"}
- Assign to one object: {"action": "assign", "name": "MyMaterial", "id": "guid"}
- Assign to multiple: {"action": "assign", "name": "MyMaterial", "ids": ["guid1", "guid2"]}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "action": {
                        "type": "string",
                        "enum": ["list", "create", "delete", "assign"],
                        "description": "The material operation to perform"
                    },
                    "name": {
                        "type": "string",
                        "description": "Material name (for create, delete, assign actions)"
                    },
                    "color": {
                        "type": "array",
                        "items": {"type": "integer"},
                        "description": "RGB color array [r, g, b] (for create action)"
                    },
                    "id": {
                        "type": "string",
                        "description": "Object GUID to assign material to (for assign action)"
                    },
                    "ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Array of object GUIDs to assign material to (for assign action)"
                    },
                    "shininess": {
                        "type": "number",
                        "description": "Material shininess 0-1 (for create action)"
                    },
                    "transparency": {
                        "type": "number",
                        "description": "Material transparency 0-1 (for create action)"
                    },
                    "reflectivity": {
                        "type": "number",
                        "description": "Material reflectivity 0-1 (for create action)"
                    }
                },
                "required": ["action"]
            }
        ),
    Tool(
        name="rhino_materials",
        description="List all materials in the document with usage reporting: objectCount, layerCount, blockDefinitionObjectCount, canPurge flag per material.",
        inputSchema={
            "type": "object",
            "properties": {},
            "required": []
        }
    ),
    Tool(
        name="rhino_material_purge",
        description="Purge unused materials from the document. Returns purged names, skipped names with reasons (which objects/layers/block definitions reference them).",
        inputSchema={
            "type": "object",
            "properties": {},
            "required": []
        }
    ),
    Tool(
        name="rhino_linetypes",
        description="List all linetypes in the document with usage reporting: objectCount, layerCount, blockDefinitionObjectCount, canPurge flag.",
        inputSchema={
            "type": "object",
            "properties": {},
            "required": []
        }
    ),
    Tool(
        name="rhino_linetype_purge",
        description="Purge unused linetypes from the document. Returns purged names, skipped names with reasons.",
        inputSchema={
            "type": "object",
            "properties": {},
            "required": []
        }
    ),
    Tool(
        name="rhino_block_layer_census",
        description="Report which layers each block definition's geometry lives on. For every non-empty block: name, objectCount, instanceCount, and per-layer breakdown with counts. Essential for understanding block-layer relationships before cleanup.",
        inputSchema={
            "type": "object",
            "properties": {},
            "required": []
        }
    ),
        Tool(
            name="rhino_intersect_curves",
            description="""Find intersections between two curves.

Returns intersection points and any overlap curves.

Example:
{"curveId1": "guid1", "curveId2": "guid2"}

Optional: tolerance (default: document tolerance)""",
            inputSchema={
                "type": "object",
                "properties": {
                    "curveId1": {"type": "string", "description": "First curve GUID"},
                    "curveId2": {"type": "string", "description": "Second curve GUID"},
                    "tolerance": {"type": "number", "description": "Intersection tolerance (optional)"}
                },
                "required": ["curveId1", "curveId2"]
            }
        ),
        Tool(
            name="rhino_intersect_curve_surface",
            description="""Find intersections between a curve and a surface/brep.

Returns intersection points and overlap curves.

Example:
{"curveId": "guid1", "surfaceId": "guid2"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "curveId": {"type": "string", "description": "Curve GUID"},
                    "surfaceId": {"type": "string", "description": "Surface or Brep GUID"},
                    "tolerance": {"type": "number", "description": "Intersection tolerance (optional)"}
                },
                "required": ["curveId", "surfaceId"]
            }
        ),
        Tool(
            name="rhino_intersect_curve_brep",
            description="""Find intersections between a curve and a brep.

Returns intersection points, overlap curves, and inside/outside point indices.

Example:
{"curveId": "guid1", "brepId": "guid2"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "curveId": {"type": "string", "description": "Curve GUID"},
                    "brepId": {"type": "string", "description": "Brep GUID"},
                    "tolerance": {"type": "number", "description": "Intersection tolerance (optional)"}
                },
                "required": ["curveId", "brepId"]
            }
        ),
        Tool(
            name="rhino_intersect_breps",
            description="""Find intersections between two breps.

Returns intersection curves as new geometry.

Example:
{"brepId1": "guid1", "brepId2": "guid2"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "brepId1": {"type": "string", "description": "First Brep GUID"},
                    "brepId2": {"type": "string", "description": "Second Brep GUID"},
                    "tolerance": {"type": "number", "description": "Intersection tolerance (optional)"}
                },
                "required": ["brepId1", "brepId2"]
            }
        ),
        Tool(
            name="rhino_intersect_plane",
            description="""Intersect a brep with a plane.

Returns intersection curves as new geometry.

Example:
{"brepId": "guid", "planeOrigin": [0, 0, 5], "planeNormal": [0, 0, 1]}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "brepId": {"type": "string", "description": "Brep GUID"},
                    "planeOrigin": _point3_schema("Plane origin point [x, y, z]"),
                    "planeNormal": _vector3_schema("Plane normal vector [x, y, z]"),
                    "tolerance": {"type": "number", "description": "Intersection tolerance (optional)"}
                },
                "required": ["brepId", "planeOrigin", "planeNormal"]
            }
        ),
        Tool(
            name="rhino_project_curve",
            description="""Project curves onto a brep/surface along a direction.

Example:
{"curveIds": ["guid1", "guid2"], "brepIds": ["guid3"], "direction": [0, 0, -1]}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "curveIds": {"type": "array", "items": {"type": "string"}, "description": "Curve GUIDs to project"},
                    "brepIds": {"type": "array", "items": {"type": "string"}, "description": "Brep/Surface GUIDs to project onto"},
                    "direction": _vector3_schema("Projection direction [x, y, z]"),
                    "tolerance": {"type": "number", "description": "Projection tolerance (optional)"}
                },
                "required": ["curveIds", "brepIds", "direction"]
            }
        ),
        Tool(
            name="rhino_pull_curve",
            description="""Pull a curve to the closest point on a brep face.

Example:
{"curveId": "guid1", "brepId": "guid2", "faceIndex": 0}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "curveId": {"type": "string", "description": "Curve GUID to pull"},
                    "brepId": {"type": "string", "description": "Brep GUID to pull onto"},
                    "faceIndex": {"type": "integer", "description": "Face index on brep (default 0)"},
                    "tolerance": {"type": "number", "description": "Pull tolerance (optional)"}
                },
                "required": ["curveId", "brepId"]
            }
        ),
        Tool(
            name="rhino_offset_curve",
            description="""Offset a curve in a plane.

Example:
{"curveId": "guid", "distance": 5.0, "plane": "World"}

plane options: "World", "CPlane", or custom {"origin": [0,0,0], "normal": [0,0,1]}
cornerStyle options: "None", "Sharp", "Round", "Smooth", "Chamfer" (default: Sharp)""",
            inputSchema={
                "type": "object",
                "properties": {
                    "curveId": {"type": "string", "description": "Curve GUID to offset"},
                    "distance": {"type": "number", "description": "Offset distance (positive or negative)"},
                    "plane": {"description": "Offset plane: 'World', 'CPlane', or {origin, normal}"},
                    "cornerStyle": {"type": "string", "enum": ["None", "Sharp", "Round", "Smooth", "Chamfer"], "description": "How to handle corners"},
                    "tolerance": {"type": "number", "description": "Offset tolerance (optional)"}
                },
                "required": ["curveId", "distance"]
            }
        ),
        Tool(
            name="rhino_offset_curve_on_surface",
            description="""Offset a curve on a surface.

Example:
{"curveId": "guid1", "surfaceId": "guid2", "distance": 5.0}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "curveId": {"type": "string", "description": "Curve GUID to offset"},
                    "surfaceId": {"type": "string", "description": "Surface GUID to offset on"},
                    "distance": {"type": "number", "description": "Offset distance"},
                    "tolerance": {"type": "number", "description": "Offset tolerance (optional)"}
                },
                "required": ["curveId", "surfaceId", "distance"]
            }
        ),
        Tool(
            name="rhino_offset_brep",
            description="""Create an offset/shell of a brep (thicken).

Returns offset breps, blend surfaces, and wall surfaces.

Example:
{"brepId": "guid", "distance": 2.0, "solid": true}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "brepId": {"type": "string", "description": "Brep GUID to offset"},
                    "distance": {"type": "number", "description": "Offset distance"},
                    "solid": {"type": "boolean", "description": "Create solid (default true)"},
                    "extend": {"type": "boolean", "description": "Extend edges (default true)"},
                    "shrink": {"type": "boolean", "description": "Shrink faces (default false)"},
                    "tolerance": {"type": "number", "description": "Offset tolerance (optional)"}
                },
                "required": ["brepId", "distance"]
            }
        ),
        Tool(
            name="rhino_split_brep",
            description="""Split a brep with cutting objects (plane, curves, or other breps).

Example with plane:
{"brepId": "guid", "planeOrigin": [0, 0, 5], "planeNormal": [0, 0, 1]}

Example with cutters:
{"brepId": "guid", "cutterIds": ["guid1", "guid2"]}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "brepId": {"type": "string", "description": "Brep GUID to split"},
                    "planeOrigin": _point3_schema("Cutting plane origin [x, y, z]"),
                    "planeNormal": _vector3_schema("Cutting plane normal [x, y, z]"),
                    "cutterIds": {"type": "array", "items": {"type": "string"}, "description": "Cutter object GUIDs (curves or breps)"},
                    "tolerance": {"type": "number", "description": "Split tolerance (optional)"}
                },
                "required": ["brepId"]
            }
        ),
        Tool(
            name="rhino_trim_brep",
            description="""Trim a brep with a cutting plane, keeping one side.

Example:
{"brepId": "guid", "planeOrigin": [0, 0, 5], "planeNormal": [0, 0, 1], "keepSide": "positive"}

keepSide: "positive" (above plane) or "negative" (below plane)""",
            inputSchema={
                "type": "object",
                "properties": {
                    "brepId": {"type": "string", "description": "Brep GUID to trim"},
                    "planeOrigin": _point3_schema("Cutting plane origin [x, y, z]"),
                    "planeNormal": _vector3_schema("Cutting plane normal [x, y, z]"),
                    "keepSide": {"type": "string", "enum": ["positive", "negative"], "description": "Which side to keep"},
                    "tolerance": {"type": "number", "description": "Trim tolerance (optional)"}
                },
                "required": ["brepId", "planeOrigin", "planeNormal", "keepSide"]
            }
        ),
        Tool(
            name="rhino_split_face",
            description="""Split a brep face with curves.

Example:
{"brepId": "guid", "faceIndex": 0, "curveIds": ["guid1", "guid2"]}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "brepId": {"type": "string", "description": "Brep GUID containing the face"},
                    "faceIndex": {"type": "integer", "description": "Face index to split"},
                    "curveIds": {"type": "array", "items": {"type": "string"}, "description": "Curve GUIDs to split with"},
                    "tolerance": {"type": "number", "description": "Split tolerance (optional)"}
                },
                "required": ["brepId", "faceIndex", "curveIds"]
            }
        ),
    Tool(
        name="rhino_split_disjoint_breps",
        description="Separate disjoint Breps into individual connected components.\nCommon after Revit exports where multiple disconnected solids are packed into single polysurfaces.\nFilters: 'ids' for specific objects, 'layer' for a whole layer, or omit both for all Breps in document.\nReturns {split, created, skipped, candidates}. On partial failure also: addFailures (component add failed, original kept), deleteFailures (original delete failed after adds, adds rolled back), rollbackFailures (rollback itself failed — document may have duplicates).",
        inputSchema={
            "type": "object",
            "properties": {
                "ids": {"type": "array", "items": {"type": "string"}, "description": "Optional: specific Brep GUIDs to check"},
                "layer": {"type": "string", "description": "Optional: only process Breps on this layer"},
                "redraw": {"type": "boolean", "description": "Redraw after split (default true)"}
            },
            "required": []
        }
    ),
)
