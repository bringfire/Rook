"""Core Rhino command, geometry, layer, selection, boolean, surface, and group schemas."""

from __future__ import annotations

from mcp.types import Tool

from ._common import _color_schema, _point3_list_schema, _point3_schema, _vector3_schema


RHINO_GEOMETRY_CORE_TOOLS: tuple[Tool, ...] = (
    Tool(
        name="rhino_command",
        description=(
            "Run a known-safe, non-interactive, fully parameterized Rhino command string. "
            "The command must start with '_'. Unknown/ambiguous/prompt-driven/unclassified "
            "commands are rejected."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "command": {
                    "type": "string",
                    "pattern": "^\\s*_",
                    "description": "Command string to execute. Must start with '_' for locale-independent execution."
                },
                "echo": {"type": "boolean", "description": "Echo command to command line (default false)"}
            },
            "required": ["command"]
        }
    ),
    Tool(
        name="rhino_viewport",
        description="Capture the current viewport to a PNG file. Returns the file path — use the Read tool to view the image. "
                    "The returned width and height are the real size of the picture in pixels. "
                    "If the picture has another shape than the viewport, Rhino can cut off the sides of the view; with zoomExtents all objects still fit. "
                    "Supports standard views (Top, Front, Perspective, etc.) and display mode override. "
                    "Use rhino_views + rhino_views_restore to capture named views.",
        inputSchema={
            "type": "object",
            "properties": {
                "width": {"type": "integer", "description": "Image width in pixels (default 800, max 4000)"},
                "height": {"type": "integer", "description": "Image height in pixels (default 600, max 4000)"},
                "view": {"type": "string", "description": "View to set before capture. Standard views: 'Top', 'Bottom', 'Front', 'Back', 'Left', 'Right', 'Perspective'. Also accepts named view names (use rhino_views to list)."},
                "displayMode": {"type": "string", "description": "Display mode to set before capture, e.g. 'Shaded', 'Rendered', 'Arctic', or a custom mode by its full name or id (use rhino_display_modes to list). The viewport keeps this mode afterwards. An unknown name, or one that two modes share, is refused and nothing is changed. While the Rhino window is minimized, a changed mode cannot be captured and the call fails."},
                "zoomExtents": {"type": "boolean", "description": "Zoom to fit all objects before capture (default false). The camera is put back afterwards. Refused if the projection of the view is locked."},
                "transparentBackground": {"type": "boolean", "description": "Transparent PNG background (default false)"},
                "scale": {"type": "integer", "description": "Output scale multiplier 1-10 (default 1). The picture is width x scale by height x scale pixels. Above about 20000 x 20000 pixels Rhino writes no picture and the call fails."},
                "drawGrid": {"type": "boolean", "description": "Draw the grid in the capture (default false)"},
                "drawWorldAxes": {"type": "boolean", "description": "Draw world axes icon (default false)"},
                "drawCPlaneAxes": {"type": "boolean", "description": "Draw construction plane axes (default false)"}
            },
            "required": []
        }
    ),
    Tool(
        name="rhino_views",
        description="List all named views saved in the document. Returns name and index for each view. "
                    "Use rhino_views_restore to activate a named view, then rhino_viewport to capture it.",
        inputSchema={
            "type": "object",
            "properties": {},
            "required": []
        }
    ),
    Tool(
        name="rhino_views_restore",
        description="Restore a named view by name. Sets the active viewport to the saved camera position and projection. "
                    "Use rhino_views to list available named views first.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Name of the named view to restore"}
            },
            "required": ["name"]
        }
    ),
    Tool(
        name="rhino_views_save",
        description="Save the current viewport camera as a named view. The view is saved to the document and can be "
                    "restored later with rhino_views_restore.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Name for the saved view"}
            },
            "required": ["name"]
        }
    ),
    Tool(
        name="rhino_display_modes",
        description="List all available display modes (Wireframe, Shaded, Rendered, Artistic, custom, etc). "
                    "Shows which mode is currently active on the viewport.",
        inputSchema={
            "type": "object",
            "properties": {},
        }
    ),
    Tool(
        name="rhino_display_mode_set",
        description="Set the active viewport's display mode persistently. Accepts a display mode name "
                    "(e.g. 'Wireframe', 'Shaded', 'Rendered', 'Artistic', 'Pen') or UUID. "
                    "Use rhino_display_modes to list available modes first.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Display mode name (case-insensitive), e.g. 'Shaded', 'Wireframe', 'Rendered'"},
                "id": {"type": "string", "description": "Display mode UUID (alternative to name)"}
            },
        }
    ),
        Tool(
            name="rhino_create",
            description="""Create geometry in Rhino. Supports: POINT, LINE, POLYLINE, CIRCLE, ARC, RECTANGLE, BOX, SPHERE, CYLINDER, CONE.

Examples:
- Point: {"type": "POINT", "point": [0, 0, 0]}
- Line: {"type": "LINE", "start": [0, 0, 0], "end": [10, 0, 0]}
- Circle: {"type": "CIRCLE", "center": [0, 0, 0], "radius": 5}
- Box: {"type": "BOX", "origin": [0, 0, 0], "width": 10, "depth": 10, "height": 5}
- Box (corner pair): {"type": "BOX", "corner1": [0, 0, 0], "corner2": [10, 10, 5]}
- Sphere: {"type": "SPHERE", "center": [0, 0, 0], "radius": 5}

Optional for all: "name", "layer", "color" (as [r,g,b], {"r":255,"g":0,"b":0}, or "#rrggbb")

The response carries the new object's id and its bbox. bbox fits the visible geometry and bboxMethod says how it was read, as in rhino_measure_bbox.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "type": {"type": "string", "description": "Geometry type: POINT, LINE, POLYLINE, CIRCLE, ARC, RECTANGLE, BOX, SPHERE, CYLINDER, CONE"},
                    "name": {"type": "string", "description": "Object name"},
                    "layer": {"type": "string", "description": "Layer path"},
                    "color": {"description": "Color as [r,g,b] array, {r,g,b} object, or #rrggbb string"},
                    "point": {
                        "type": "array",
                        "items": {"type": "number"},
                        "minItems": 3,
                        "maxItems": 3,
                        "description": "For POINT: [x, y, z]",
                    },
                    "location": {
                        "type": "array",
                        "items": {"type": "number"},
                        "minItems": 3,
                        "maxItems": 3,
                        "description": "Alias for POINT point [x, y, z]",
                    },
                    "start": {
                        "type": "array",
                        "items": {"type": "number"},
                        "minItems": 3,
                        "maxItems": 3,
                        "description": "For LINE: start point [x, y, z]",
                    },
                    "end": {
                        "type": "array",
                        "items": {"type": "number"},
                        "minItems": 3,
                        "maxItems": 3,
                        "description": "For LINE: end point [x, y, z]",
                    },
                    "points": {
                        "type": "array",
                        "items": {
                            "type": "array",
                            "items": {"type": "number"},
                            "minItems": 3,
                            "maxItems": 3,
                        },
                        "description": "For POLYLINE: array of [x, y, z] points",
                    },
                    "center": {
                        "type": "array",
                        "items": {"type": "number"},
                        "minItems": 3,
                        "maxItems": 3,
                        "description": "For CIRCLE, ARC, SPHERE, CYLINDER, CONE: center [x, y, z]",
                    },
                    "base": {
                        "type": "array",
                        "items": {"type": "number"},
                        "minItems": 3,
                        "maxItems": 3,
                        "description": "Alias for CYLINDER and CONE base center [x, y, z]",
                    },
                    "plane": {
                        "type": "string",
                        "description": "For CIRCLE and ARC orientation: XY, XZ, or YZ. Defaults to XY.",
                    },
                    "radius": {"type": "number", "description": "For CIRCLE, ARC, SPHERE, CYLINDER, CONE. Must be positive."},
                    "origin": {
                        "type": "array",
                        "items": {"type": "number"},
                        "minItems": 3,
                        "maxItems": 3,
                        "description": "For RECTANGLE, BOX: origin [x, y, z]",
                    },
                    "corner": {
                        "type": "array",
                        "items": {"type": "number"},
                        "minItems": 3,
                        "maxItems": 3,
                        "description": "Alias for origin on RECTANGLE and BOX",
                    },
                    "corner1": {
                        "type": "array",
                        "items": {"type": "number"},
                        "minItems": 3,
                        "maxItems": 3,
                        "description": "For BOX: first diagonal corner [x, y, z]",
                    },
                    "corner2": {
                        "type": "array",
                        "items": {"type": "number"},
                        "minItems": 3,
                        "maxItems": 3,
                        "description": "For BOX: second diagonal corner [x, y, z]",
                    },
                    "width": {"type": "number", "description": "For RECTANGLE, BOX: positive width in +X"},
                    "height": {"type": "number", "description": "For RECTANGLE and BOX: positive height in +Z. For CYLINDER and CONE: non-zero height along Z."},
                    "depth": {"type": "number", "description": "For BOX: positive depth in +Y"},
                    "x": {"type": "number", "description": "Alias for BOX width"},
                    "y": {"type": "number", "description": "Alias for BOX depth"},
                    "z": {"type": "number", "description": "Alias for BOX height"},
                    "startAngle": {"type": "number", "description": "For ARC: start angle in degrees"},
                    "endAngle": {"type": "number", "description": "For ARC: end angle in degrees"}
                },
                "required": ["type"]
            }
        ),
    Tool(
        name="rhino_delete",
        description=(
            "Delete objects by their IDs. Ids that were not deleted are returned in failedIds, "
            "with the cause per id in failureReasons: not_found, hidden, locked or not_deletable. "
            "A hidden object (mode hidden in rhino_objects: one hidden with Hide, not merely on a "
            "turned-off layer) is refused unless `includeHidden: true` is passed. Locked objects "
            "(mode locked) and objects on a locked layer (layerLocked true) are never deleted. "
            "An object on a turned-off layer is deleted like any other."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "ids": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "List of object GUIDs to delete"
                },
                "includeHidden": {
                    "type": "boolean",
                    "description": (
                        "Opt-in, default false. Also delete ids whose mode is hidden. "
                        "Does not override a lock. (rhino_objects has a different, wider "
                        "flag, includeUnlisted.)"
                    ),
                },
            },
            "required": ["ids"]
        }
    ),
        Tool(
            name="rhino_transform",
            description="""Transform objects (move, rotate, scale, mirror).

Examples:
- Move: {"ids": ["guid"], "operation": "move", "vector": [10, 0, 0]}
- Rotate: {"ids": ["guid"], "operation": "rotate", "angle": 45, "axis": [0, 0, 1], "center": [0, 0, 0]}
- Scale: {"ids": ["guid"], "operation": "scale", "factor": 2, "center": [0, 0, 0]}
- Mirror: {"ids": ["guid"], "operation": "mirror", "planeOrigin": [0, 0, 0], "planeNormal": [1, 0, 0]}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "List of object GUIDs to transform"
                    },
                    "operation": {"type": "string", "description": "Transform type: move, rotate, scale, mirror"},
                    "vector": _vector3_schema("For move: translation vector [x, y, z]"),
                    "angle": {"type": "number", "description": "For rotate: angle in degrees"},
                    "axis": _vector3_schema("For rotate: rotation axis [x, y, z]"),
                    "center": _point3_schema("For rotate/scale: center point [x, y, z]"),
                    "factor": {"type": "number", "description": "For scale: scale factor"},
                    "planeOrigin": _point3_schema("For mirror: plane origin [x, y, z]"),
                    "planeNormal": _vector3_schema("For mirror: plane normal [x, y, z]")
                },
                "required": ["ids", "operation"]
            }
        ),
    Tool(
        name="rhino_copy",
        description="Copy objects, optionally with an offset.",
        inputSchema={
            "type": "object",
            "properties": {
                "ids": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "List of object GUIDs to copy"
                },
                "offset": _vector3_schema("Optional offset vector [x, y, z]")
            },
            "required": ["ids"]
        }
    ),
    Tool(
        name="rhino_layer_create",
        description="Create a new layer with optional properties.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Layer name. Must be a single segment; do not include '::'"},
                "color": {"type": "array", "items": {"type": "integer"}, "description": "Layer color as [r, g, b]"},
                "plotColor": {"type": "array", "items": {"type": "integer"}, "description": "Print color as [r, g, b]"},
                "plotWeight": {"type": "number", "description": "Print width in mm (0 = default)"},
                "parent": {"type": "string", "description": "Existing parent layer name or full path"},
                "visible": {"type": "boolean", "description": "Layer visibility (default true)"},
                "locked": {"type": "boolean", "description": "Layer locked state (default false)"},
                "linetype": {"type": "string", "description": "Linetype name (e.g. 'Continuous', 'Dashed')"},
                "linetypeIndex": {"type": "integer", "description": "Linetype table index (-1 = default/Continuous)"},
                "material": {"type": "string", "description": "Render material name"},
                "materialIndex": {"type": "integer", "description": "Material table index (-1 = no material)"}
            },
            "required": ["name"]
        }
    ),
    Tool(
        name="rhino_layer_create_batch",
        description="Create multiple layers in one call from explicit key/parentKey relationships. All layers are created under a single undo record (Ctrl+Z reverts all). Validates all names and keys before creating.",
        inputSchema={
            "type": "object",
            "properties": {
                "layers": {
                    "type": "array",
                    "description": "Layer specs to create. Each item must include {key, name} and may include {parentKey, color, plotColor, plotWeight, linetype, material, visible, locked}.",
                    "items": {
                        "type": "object",
                        "properties": {
                            "key": {"type": "string", "description": "Unique local key for this batch item"},
                            "name": {"type": "string", "description": "Single-segment layer name for this node"},
                            "parentKey": {"type": "string", "description": "Optional local key of this item's parent within the same batch"},
                            "color": {"type": "array", "items": {"type": "integer"}, "description": "Layer color as [r, g, b]"},
                            "plotColor": {"type": "array", "items": {"type": "integer"}, "description": "Print color as [r, g, b]"},
                            "plotWeight": {"type": "number", "description": "Print width in mm (0 = default)"},
                            "visible": {"type": "boolean", "description": "Layer visibility (default true)"},
                            "locked": {"type": "boolean", "description": "Layer locked state (default false)"},
                            "linetype": {"type": "string", "description": "Linetype name"},
                            "linetypeIndex": {"type": "integer", "description": "Linetype table index (-1 = default)"},
                            "material": {"type": "string", "description": "Render material name"},
                            "materialIndex": {"type": "integer", "description": "Material table index (-1 = none)"}
                        },
                        "required": ["key", "name"]
                    }
                },
                "rootParent": {"type": "string", "description": "Optional existing parent layer name or full path for top-level batch items"}
            },
            "required": ["layers"]
        }
    ),
    Tool(
        name="rhino_layer_delete",
        description=(
            "Delete an empty layer. Refused, with the reason, while anything holds "
            "the layer: objects (hidden objects, lights and objects on a turned-off layer "
            "count, although rhino_objects does not list them), child layers, block "
            "definition geometry, or being the current layer. There is no purge "
            "option: this tool never deletes objects. Use rhino_layer_dependencies "
            "to see the holders first."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Layer name to delete"}
            },
            "required": ["name"]
        }
    ),
    Tool(
        name="rhino_layer_visibility",
        description="Set layer visibility.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Layer name"},
                "visible": {"type": "boolean", "description": "Visibility state"}
            },
            "required": ["name", "visible"]
        }
    ),
    Tool(
        name="rhino_layer_lock",
        description="Set layer lock state.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Layer name"},
                "locked": {"type": "boolean", "description": "Lock state"}
            },
            "required": ["name", "locked"]
        }
    ),
    Tool(
        name="rhino_layer_current",
        description="Set the current layer.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Layer name to set as current"}
            },
            "required": ["name"]
        }
    ),
    Tool(
        name="rhino_layer_set_properties",
        description="""Set any combination of layer properties in a single call. The 'set' object can include any subset of: rename, parent, color, plotColor, plotWeight, linetype, linetypeIndex, material, materialIndex, visible, locked. Only provided fields are modified.""",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Target layer (name or full path)"},
                "set": {
                    "type": "object",
                    "description": "Properties to modify. All fields optional.",
                    "properties": {
                        "rename": {"type": "string", "description": "New name for the layer"},
                        "parent": {"type": ["string", "null"], "description": "New parent layer path, or null to make top-level"},
                        "color": {"type": "array", "items": {"type": "integer"}, "description": "[r, g, b] display color"},
                        "plotColor": {"type": "array", "items": {"type": "integer"}, "description": "[r, g, b] print color"},
                        "plotWeight": {"type": "number", "description": "Print width in mm (0 = default)"},
                        "linetype": {"type": "string", "description": "Linetype name (e.g. 'Continuous', 'Dashed')"},
                        "linetypeIndex": {"type": "integer", "description": "Linetype table index"},
                        "material": {"type": "string", "description": "Render material name"},
                        "materialIndex": {"type": "integer", "description": "Material table index"},
                        "visible": {"type": "boolean", "description": "Visibility state"},
                        "locked": {"type": "boolean", "description": "Lock state"}
                    }
                }
            },
            "required": ["name", "set"]
        }
    ),
    Tool(
        name="rhino_layer_set_properties_batch",
        description=(
            "Batch apply layer property changes to multiple layers in one call. Each item has "
            "{name, set} with the same 'set' shape as the single-target tool. Single UndoScope "
            "wraps the whole batch; one Ctrl+Z reverts all routed changes.\n\n"
            "Best-effort semantics: a malformed or unresolvable item is skipped with a structured "
            "error record; batch continues. Error codes emitted in errors[].error:\n"
            "  - shape errors: invalid_name, invalid_set, invalid_rename, invalid_parent, "
            "invalid_color, invalid_plot_color, invalid_plot_weight, invalid_linetype, "
            "invalid_linetype_index, invalid_material, invalid_material_index, invalid_visible, "
            "invalid_locked\n"
            "  - resolution errors: not_found, parent_not_found, linetype_not_found, "
            "material_not_found, name_collision, cycle_detected\n"
            "  - other: no_changes, modify_failed, exception\n\n"
            "Resolution timing: each item resolves name, parent, collisions, linetype, and "
            "material against the current document state at that item's turn. Order is observable "
            "within a batch but cross-item dependency choreography is NOT a guarantee. Callers "
            "sequence separately if strict ordering is required.\n\n"
            "Returns compact summary {routed, skipped, total, errors[]}. errors[].name always "
            "echoes the request item's name verbatim (even for malformed values like 123 or null). "
            "Optional extras rename/parent/message included for diagnostic retry."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "items": {
                    "type": "array",
                    "description": "Per-layer set-properties items",
                    "items": {
                        "type": "object",
                        "properties": {
                            "name": {"type": "string", "description": "Target layer (name or full path)"},
                            "set": {
                                "type": "object",
                                "description": "Properties to modify; same shape as rhino_layer_set_properties",
                                "properties": {
                                    "rename": {"type": "string"},
                                    "parent": {"type": ["string", "null"]},
                                    "color": {"type": "array", "items": {"type": "integer"}},
                                    "plotColor": {"type": "array", "items": {"type": "integer"}},
                                    "plotWeight": {"type": "number"},
                                    "linetype": {"type": "string"},
                                    "linetypeIndex": {"type": "integer"},
                                    "material": {"type": "string"},
                                    "materialIndex": {"type": "integer"},
                                    "visible": {"type": "boolean"},
                                    "locked": {"type": "boolean"}
                                }
                            }
                        },
                        "required": ["name", "set"]
                    }
                },
                "redraw": {"type": "boolean", "description": "Redraw viewport after batch (default true)."}
            },
            "required": ["items"]
        }
    ),
    Tool(
        name="rhino_layer_rename",
        description="Rename a layer. All objects remain on the layer.",
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Current layer name or full path"},
                "newName": {"type": "string", "description": "New name (single segment, no :: separators)"}
            },
            "required": ["name", "newName"]
        }
    ),
    Tool(
        name="rhino_layer_move_objects",
        description=(
            "Move all objects from one layer to another. Source layer is not deleted. "
            "All means every undeleted object in the model, as in rhino_layer_merge: hidden "
            "objects are moved too (they stay hidden) and are counted in hiddenObjectsMoved, lights "
            "are moved, and a source layer that is turned off is moved in full. Geometry inside "
            "block definitions is not moved (use rhino_block_set_layers)."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "source": {"type": "string", "description": "Source layer name or full path"},
                "target": {"type": "string", "description": "Target layer name or full path"}
            },
            "required": ["source", "target"]
        }
    ),
    Tool(
        name="rhino_layer_merge",
        description=(
            "Move all objects from source to target layer, then delete the source layer. "
            "Source must have no child layers and must not be the current layer. "
            "Hidden objects on the source layer are moved too (they stay hidden) and are "
            "counted in hiddenObjectsMoved, and lights are moved as well; otherwise they "
            "would keep the source layer alive."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "source": {"type": "string", "description": "Source layer to merge away"},
                "target": {"type": "string", "description": "Target layer to receive objects"}
            },
            "required": ["source", "target"]
        }
    ),
    Tool(
        name="rhino_layer_dependencies",
        description=(
            "Analyze what holds a layer alive: direct objects, block definition references, "
            "child layers, and whether it is the current layer. Returns canDelete indicating "
            "if the layer can be safely deleted, and blockers listing each reason it cannot. "
            "directObjects counts every undeleted object, including hidden objects, lights and "
            "objects on a turned-off layer (rhino_objects lists none of these); hiddenObjects, "
            "hiddenObjectTypes and hiddenObjectIds describe the hidden ones, lightObjects counts "
            "the lights, and layerVisible says whether the layer is on. "
            "deletedObjectsInUndo is informational: objects in the deleted state that Rhino "
            "keeps for undo do not block a delete."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Layer name or full path to analyze"}
            },
            "required": ["name"]
        }
    ),
    Tool(
        name="rhino_select_by_type",
        description=(
            "Select objects by their geometry type. An unrecognized type is rejected with "
            "invalid_input and the accepted values; nothing is selected or cleared."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "type": {
                    "type": "string",
                    "description": (
                        "Object type (case-insensitive). Accepted values: "
                        "point, curve, line, circle, arc, polyline, surface, brep, mesh, "
                        "extrusion, subd, annotation, text, hatch, block, pointset, "
                        "instancereference, textdot, clipplane, detail. "
                        "line, circle, arc and polyline all select curves; text selects "
                        "annotations; block is instancereference. Any other value is "
                        "rejected with invalid_input (it does not fall back to selecting "
                        "every object)."
                    ),
                },
                "clear": {"type": "boolean", "description": "Clear existing selection first (default true)"}
            },
            "required": ["type"]
        }
    ),
    Tool(
        name="rhino_select_by_name",
        description="Select objects by name pattern (supports * and ? wildcards).",
        inputSchema={
            "type": "object",
            "properties": {
                "namePattern": {"type": "string", "description": "Name pattern (e.g., 'Box*' or 'Object_?')"},
                "clear": {"type": "boolean", "description": "Clear existing selection first (default true)"}
            },
            "required": ["namePattern"]
        }
    ),
    Tool(
        name="rhino_select_all",
        description="Select all objects.",
        inputSchema={"type": "object", "properties": {}, "required": []}
    ),
    Tool(
        name="rhino_select_none",
        description="Deselect all objects.",
        inputSchema={"type": "object", "properties": {}, "required": []}
    ),
    Tool(
        name="rhino_select_invert",
        description="Invert the current selection.",
        inputSchema={"type": "object", "properties": {}, "required": []}
    ),
    Tool(
        name="rhino_deselect",
        description="Deselect specific objects by their IDs.",
        inputSchema={
            "type": "object",
            "properties": {
                "ids": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "List of object GUIDs to deselect"
                }
            },
            "required": ["ids"]
        }
    ),
    Tool(
        name="rhino_measure_distance",
        description=(
            "Measure distance between two points or two objects. Between points the result is "
            "exact. Between objects (fromId, toId) it is an approximation from their bounding "
            "boxes, marked method: bounding_box_approximation: closestPointOnFrom and "
            "closestPointOnTo are points on the boxes, not on the objects, and the true gap can "
            "differ. Boxes that overlap are 0 apart, whether or not the objects touch; both points "
            "are then the center of the overlap. fromBox and toBox say how each box was read, as in "
            "rhino_measure_bbox. An object without a bounding box, such as an empty block, is refused. "
            "rhino_closest_point measures from a point to a curve, mesh or surface, but it ignores "
            "trimmed edges and holes and does not take block instances."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "from": _point3_schema("Start point [x, y, z]"),
                "to": _point3_schema("End point [x, y, z]"),
                "fromId": {"type": "string", "description": "First object GUID (alternative to 'from' point)"},
                "toId": {"type": "string", "description": "Second object GUID (alternative to 'to' point)"}
            },
            "required": []
        }
    ),
    Tool(
        name="rhino_measure_area",
        description="Calculate the surface area of an object.",
        inputSchema={
            "type": "object",
            "properties": {
                "id": {"type": "string", "description": "Object GUID"}
            },
            "required": ["id"]
        }
    ),
    Tool(
        name="rhino_measure_volume",
        description="Calculate the volume of a closed solid.",
        inputSchema={
            "type": "object",
            "properties": {
                "id": {"type": "string", "description": "Object GUID (must be a closed solid)"}
            },
            "required": ["id"]
        }
    ),
    Tool(
        name="rhino_measure_length",
        description="Calculate the length of a curve.",
        inputSchema={
            "type": "object",
            "properties": {
                "id": {"type": "string", "description": "Curve object GUID"}
            },
            "required": ["id"]
        }
    ),
    Tool(
        name="rhino_measure_bbox",
        description=(
            "Get the world-axis bounding box of an object's visible geometry: min, max, and "
            "width (X), depth (Y), height (Z) in model units. The box follows trimmed edges, not "
            "the larger surfaces behind them. For a block instance it covers every object in the "
            "block, nested blocks included, and like Rhino's own box it counts objects on a "
            "turned-off layer inside the block, which are not drawn. An object with nothing to "
            "bound, such as an empty block, is an error. bboxMethod says how it was read: tight_geometry or "
            "tight_object fits the geometry; loose_fallback means no tight box was available and "
            "the true size may be smaller; incomplete means part of a block could not be read, "
            "bboxIssue says which, and the box covers only the rest. bboxSampled: true, common for "
            "curved parts, means the highest point of a curved face was found by sampling: the box "
            "is accurate as far as tested, but a very small bulge on a dense freeform surface could "
            "be missed."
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
        name="rhino_measure_centroid",
        description=(
            "Get the centroid/center point of an object. centroidMethod says what it is: "
            "area_centroid is the centroid of the surface area (of a solid's skin, not its volume) "
            "or of the region inside a closed planar curve; projected_area_centroid is that of a "
            "closed non-planar curve projected onto the world XY plane, whose height is not "
            "meaningful; curve_midpoint is the middle of an open curve's parameter range; point is "
            "the point itself; bbox_center is only the center of the bounding box, used for block "
            "instances and anything else without an area, with bboxMethod as in rhino_measure_bbox."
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
            name="rhino_boolean",
            description="""Perform boolean operations on solids (union, difference, intersection).

Examples:
- Union: {"operation": "union", "ids": ["guid1", "guid2"]}
- Difference: {"operation": "difference", "targetId": "guid1", "toolIds": ["guid2"]}
- Intersection: {"operation": "intersection", "ids": ["guid1", "guid2"]}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "operation": {"type": "string", "description": "Boolean operation: union, difference, intersection"},
                    "ids": {"type": "array", "items": {"type": "string"}, "description": "Object GUIDs for union/intersection"},
                    "targetId": {"type": "string", "description": "Target object GUID for difference"},
                    "toolIds": {"type": "array", "items": {"type": "string"}, "description": "Tool object GUIDs for difference"},
                    "deleteInputs": {"type": "boolean", "description": "Delete the inputs that the result replaces (default true). Inputs that do not overlap the target stay, and so do inputs that a union did not join to another one and the cutters of a split; the response lists what is left in remainingInputIds. false keeps every input."}
                },
                "required": ["operation"]
            }
        ),
    Tool(
        name="rhino_create_loft",
        description=(
            "Create lofted brep(s) through 2+ profile curves. Typed Phase 1 "
            "route (POST /surface/loft). Plural-contract: response is "
            "{objects: [ObjectSnapshot, ...]} even when the loft factory "
            "returns exactly one brep. loftType values: Normal (default), "
            "Loose, Tight, Straight, Uniform, Developable. Convergence "
            "points startPoint/endPoint are incompatible with closed=true."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "curveIds": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Profile curve GUIDs (≥ 2)",
                    "minItems": 2,
                },
                "loftType": {
                    "type": "string",
                    "description": "Loft fit style (default Normal)",
                    "enum": ["Normal", "Loose", "Tight", "Straight", "Uniform", "Developable"],
                },
                "closed": {"type": "boolean", "description": "Close the loft (default false). Incompatible with startPoint/endPoint."},
                "startPoint": _point3_schema("Convergence point at loft start [x,y,z]"),
                "endPoint": _point3_schema("Convergence point at loft end [x,y,z]"),
                "name": {"type": "string", "description": "Object name (applied to every brep)"},
                "layer": {"type": "string", "description": "Layer path (must exist in document)"},
                "color": {"type": "string", "description": "Object color (e.g. '255,128,0' or '#ff8000')"},
                "visible": {"type": "boolean", "description": "Object visibility (default true)"},
            },
            "required": ["curveIds"]
        }
    ),
    Tool(
        name="rhino_create_sweep1",
        description=(
            "Sweep profile curve(s) along a single rail to create brep(s). "
            "Typed Phase 1 route (POST /surface/sweep1). Plural-contract: "
            "response is {objects: [ObjectSnapshot, ...]} even when the "
            "factory returns exactly one brep. style='Freeform' (default) "
            "or 'Roadlike' (requires roadlikeUp direction vector). "
            "AlignWithSurface is deferred to Phase 2."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "railId": {"type": "string", "description": "Rail curve GUID"},
                "profileIds": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Profile curve GUIDs (≥ 1)",
                    "minItems": 1,
                },
                "closed": {"type": "boolean", "description": "Close the sweep (default false)"},
                "style": {
                    "type": "string",
                    "description": "Sweep orientation style (default Freeform)",
                    "enum": ["Freeform", "Roadlike"],
                },
                "roadlikeUp": _vector3_schema("Up direction [x,y,z] for Roadlike style (required iff style='Roadlike')"),
                "name": {"type": "string", "description": "Object name (applied to every brep)"},
                "layer": {"type": "string", "description": "Layer path (must exist in document)"},
                "color": {"type": "string", "description": "Object color"},
                "visible": {"type": "boolean", "description": "Object visibility (default true)"},
            },
            "required": ["railId", "profileIds"]
        }
    ),
    Tool(
        name="rhino_create_sweep2",
        description=(
            "Sweep profile curve(s) between two rails to create brep(s). "
            "Typed Phase 1 route (POST /surface/sweep2). Plural-contract. "
            "maintainHeight=true preserves cross-section height when rails "
            "diverge. rail1Id and rail2Id must reference distinct objects."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "rail1Id": {"type": "string", "description": "First rail GUID"},
                "rail2Id": {"type": "string", "description": "Second rail GUID (distinct from rail1Id)"},
                "profileIds": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Profile curve GUIDs (≥ 1)",
                    "minItems": 1,
                },
                "closed": {"type": "boolean", "description": "Close the sweep (default false)"},
                "maintainHeight": {"type": "boolean", "description": "Preserve cross-section height when rails diverge (default false)"},
                "name": {"type": "string", "description": "Object name"},
                "layer": {"type": "string", "description": "Layer path"},
                "color": {"type": "string", "description": "Object color"},
                "visible": {"type": "boolean", "description": "Object visibility (default true)"},
            },
            "required": ["rail1Id", "rail2Id", "profileIds"]
        }
    ),
    Tool(
        name="rhino_create_revolve",
        description=(
            "Revolve a profile curve around a line axis to create a brep. "
            "Typed Phase 1 route (POST /surface/revolve). Singular contract: "
            "response is a bare ObjectSnapshot. axisStart + axisEnd are "
            "REQUIRED (no implicit default axis); startAngle + endAngle "
            "are degrees (defaults 0 and 360). Supports partial revolve "
            "(e.g. startAngle=90, endAngle=270)."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "curveId": {"type": "string", "description": "Profile curve GUID"},
                "axisStart": _point3_schema("Axis line start [x,y,z]"),
                "axisEnd": _point3_schema("Axis line end [x,y,z] — must differ from axisStart"),
                "startAngle": {"type": "number", "description": "Sweep start angle in degrees (default 0)"},
                "endAngle": {"type": "number", "description": "Sweep end angle in degrees (default 360)"},
                "name": {"type": "string", "description": "Object name"},
                "layer": {"type": "string", "description": "Layer path (must exist in document)"},
                "color": {"type": "string", "description": "Object color"},
                "visible": {"type": "boolean", "description": "Object visibility (default true)"},
            },
            "required": ["curveId", "axisStart", "axisEnd"]
        }
    ),
    Tool(
        name="rhino_create_pipe",
        description=(
            "Create a pipe brep by sweeping a circular cross-section along a rail "
            "curve. Typed Phase 1 route (POST /surface/pipe) — prefer over the "
            "legacy /create dispatcher. Provide either uniform 'radius' OR both "
            "'startRadius' and 'endRadius' (variable radius), never both forms. "
            "Returns the full ObjectSnapshot on success."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "curveId": {"type": "string", "description": "Rail curve GUID"},
                "radius": {"type": "number", "description": "Uniform pipe radius (> 0). Mutually exclusive with startRadius/endRadius."},
                "startRadius": {"type": "number", "description": "Radius at curve start (> 0). Requires endRadius."},
                "endRadius": {"type": "number", "description": "Radius at curve end (> 0). Requires startRadius."},
                "cap": {"type": "boolean", "description": "Cap ends if curve is closed (default true)"},
                "tolerance": {"type": "number", "description": "Fit tolerance (> 0). Defaults to doc.ModelAbsoluteTolerance."},
                "name": {"type": "string", "description": "Object name"},
                "layer": {"type": "string", "description": "Layer path (must exist in document)"},
                "color": {"type": "string", "description": "Object color (e.g. '255,128,0' or '#ff8000')"},
                "visible": {"type": "boolean", "description": "Object visibility (default true)"},
            },
            "required": ["curveId"]
        }
    ),
    Tool(
        name="rhino_create_edge_srf",
        description=(
            "Create a brep from 2-4 boundary curves via Brep.CreateEdgeSurface. "
            "Typed Phase 2 route (POST /surface/edge). Singular-contract — returns "
            "the full ObjectSnapshot on success. Factory is empirically permissive: "
            "disconnected / coincident / zero-length / 3D non-planar curve sets "
            "still produce a valid brep (see Common Plan permissiveness note). "
            "Strict attribute handling: unknown layer / unparseable color / "
            "non-boolean visible surface as structured invalid_input."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "curveIds": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "2 to 4 boundary curve GUIDs.",
                    "minItems": 2,
                    "maxItems": 4,
                },
                "name": {"type": "string", "description": "Object name."},
                "layer": {"type": "string", "description": "Layer path (must exist in document)."},
                "color": _color_schema("Object color — accepts hex string '#rrggbb', array [r,g,b] (ints 0-255), or object {r,g,b}."),
                "visible": {"type": "boolean", "description": "Object visibility (default true)."},
            },
            "required": ["curveIds"]
        }
    ),
    Tool(
        name="rhino_create_patch",
        description=(
            "Fit a brep surface through curves / points / point clouds, "
            "optionally constrained by a starting seed surface. Typed "
            "Phase 2 route (POST /surface/patch). Singular-contract. "
            "Dispatches between two RhinoCommon overloads based on "
            "startingSurfaceId presence — seeded path uses Brep.CreatePatch "
            "overload 3 (with flexibility / surfacePull), no-seed path "
            "uses overload 2 (simpler 4-arg form). flexibility and "
            "surfacePull require startingSurfaceId; they are rejected "
            "with invalid_input otherwise because the factory's no-seed "
            "overload ignores them silently. Worker-thread rejects "
            "uSpans/vSpans <= 0 (invalid_spans), flexibility <= 0 "
            "(invalid_flexibility), and tolerance <= 0 (invalid_input) "
            "because the factory silently coerces bad values into "
            "garbage geometry. geometryIds accepts Curve / Point / "
            "PointCloud — other classes rejected as invalid_geometry_class. "
            "startingSurfaceId accepts Surface or single-face Brep "
            "(auto-extracts UnderlyingSurface); multi-face Brep or "
            "other classes rejected as invalid_seed_class."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "geometryIds": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "GUIDs of input Curve / Point / PointCloud objects (min 1).",
                    "minItems": 1,
                },
                "startingSurfaceId": {
                    "type": "string",
                    "description": "Optional seed surface GUID (Surface or single-face Brep). Enables flexibility / surfacePull.",
                },
                "uSpans": {
                    "type": "integer",
                    "description": "U-direction span count (> 0, default 10).",
                    "exclusiveMinimum": 0,
                },
                "vSpans": {
                    "type": "integer",
                    "description": "V-direction span count (> 0, default 10).",
                    "exclusiveMinimum": 0,
                },
                "flexibility": {
                    "type": "number",
                    "description": "Seed-fit flexibility (> 0, default 1.0). Requires startingSurfaceId.",
                    "exclusiveMinimum": 0,
                },
                "surfacePull": {
                    "type": "number",
                    "description": "Seed-fit pull strength (any real, default 1.0; factory-governed semantics). Requires startingSurfaceId.",
                },
                "tolerance": {
                    "type": "number",
                    "description": "Fit tolerance (> 0, default doc.ModelAbsoluteTolerance).",
                    "exclusiveMinimum": 0,
                },
                "name": {"type": "string", "description": "Object name."},
                "layer": {"type": "string", "description": "Layer path (must exist in document)."},
                "color": _color_schema("Object color — accepts hex string '#rrggbb', array [r,g,b] (ints 0-255), or object {r,g,b}."),
                "visible": {"type": "boolean", "description": "Object visibility (default true)."},
            },
            "required": ["geometryIds"]
        }
    ),
    Tool(
        name="rhino_create_network_srf",
        description=(
            "Fit a NURBS surface through a network of curves. Typed "
            "Phase 2 route (POST /surface/network). Singular-contract; "
            "result is wrapped as a single-face Brep for response-shape "
            "parity with other /surface/* creators. Two input forms (XOR): "
            "'curveIds' auto-detects U/V partitioning from a single list "
            "(min 2 curves); or explicit 'uCurveIds' + 'vCurveIds' (each "
            "min 1) fixes the U/V direction. Single 'continuity' param "
            "applied uniformly on the explicit form (asymmetric "
            "per-direction-per-end continuity deferred). Worker-thread "
            "rejects continuity outside {0,1,2} as invalid_continuity; "
            "rejects any tolerance <= 0 as invalid_input (factory "
            "silently coerces bad values). Empirically-stable "
            "operation_failed cases include 2 parallel lines (no "
            "crossing network) and disjoint far-apart curves; "
            "single-curve input is rejected at the worker thread as "
            "invalid_input via the curveIds min-count rule, not as "
            "operation_failed."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "curveIds": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Auto-detect form: curve GUIDs forming a network (min 2).",
                    "minItems": 2,
                },
                "uCurveIds": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Explicit form: U-direction curves (min 1). Requires vCurveIds.",
                    "minItems": 1,
                },
                "vCurveIds": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Explicit form: V-direction curves (min 1). Requires uCurveIds.",
                    "minItems": 1,
                },
                "continuity": {
                    "type": "integer",
                    "description": "Edge continuity: 0=Position, 1=Tangency (default), 2=Curvature.",
                    "minimum": 0,
                    "maximum": 2,
                },
                "edgeTolerance": {
                    "type": "number",
                    "description": "Edge-matching tolerance (> 0, default doc.ModelAbsoluteTolerance).",
                    "exclusiveMinimum": 0,
                },
                "interiorTolerance": {
                    "type": "number",
                    "description": "Interior-fit tolerance (> 0, default doc.ModelAbsoluteTolerance).",
                    "exclusiveMinimum": 0,
                },
                "angleTolerance": {
                    "type": "number",
                    "description": "Angle tolerance in radians (> 0, default doc.ModelAngleToleranceRadians).",
                    "exclusiveMinimum": 0,
                },
                "name": {"type": "string", "description": "Object name."},
                "layer": {"type": "string", "description": "Layer path (must exist in document)."},
                "color": _color_schema("Object color — accepts hex string '#rrggbb', array [r,g,b] (ints 0-255), or object {r,g,b}."),
                "visible": {"type": "boolean", "description": "Object visibility (default true)."},
            },
            "oneOf": [
                {"required": ["curveIds"]},
                {"required": ["uCurveIds", "vCurveIds"]},
            ],
        }
    ),
    Tool(
        name="rhino_blend_curves",
        description=(
            "Create a blend curve between two existing curves at a given "
            "continuity. Typed Phase 2 route (POST /curve/blend). Uses "
            "Curve.CreateBlendCurve(curveA, curveB, continuity) — overload 1. "
            "First /curve/* route on the managed-bridge (reuse) substrate "
            "(existing /curve/* routes are direct-sdk). Singular-contract — "
            "returns the full ObjectSnapshot on success, including curve-class "
            "ObjectSnapshot fields. Factory is empirically permissive; see "
            "Common Plan permissiveness note. Reverse flags, bulge controls, "
            "and asymmetric per-end continuity are deferred (not in PR-1 scope)."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "curve1Id": {"type": "string", "description": "First curve GUID."},
                "curve2Id": {"type": "string", "description": "Second curve GUID."},
                "continuity": {
                    "type": "string",
                    "enum": ["Position", "Tangency", "Curvature"],
                    "description": "Blend continuity (default 'Tangency'): Position=G0, Tangency=G1, Curvature=G2.",
                },
                "name": {"type": "string", "description": "Object name."},
                "layer": {"type": "string", "description": "Layer path (must exist in document)."},
                "color": _color_schema("Object color — accepts hex string '#rrggbb', array [r,g,b] (ints 0-255), or object {r,g,b}."),
                "visible": {"type": "boolean", "description": "Object visibility (default true)."},
            },
            "required": ["curve1Id", "curve2Id"]
        }
    ),
    Tool(
        name="rhino_curve_boolean_union",
        description=(
            "Boolean UNION of closed planar curves. Typed Phase 2 route "
            "(POST /curve/boolean with operation='union'). Uses "
            "Curve.CreateBooleanUnion. Accepts 2 or more closed coplanar "
            "curves; returns {objects: [ObjectSnapshot, ...]} (plural "
            "contract — even when the factory returns a single envelope "
            "curve, the response is wrapped). Factory produces empty for "
            "non-coplanar, open, self-intersecting, or degenerate inputs; "
            "empty result surfaces as operation_failed with a diagnostic "
            "message — no route-specific error code classifies the cause "
            "further. Non-positive tolerance rejected on worker thread as "
            "invalid_input. Region form (Curve.CreateBooleanRegions) is "
            "deferred."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "curveIds": {
                    "type": "array",
                    "items": {"type": "string"},
                    "minItems": 2,
                    "description": "Array of 2+ closed planar curve GUIDs.",
                },
                "tolerance": {
                    "type": "number",
                    "description": "Boolean tolerance (default doc.ModelAbsoluteTolerance). Must be > 0.",
                },
                "name": {"type": "string", "description": "Object name (applied to every output curve)."},
                "layer": {"type": "string", "description": "Layer path (must exist in document)."},
                "color": _color_schema("Object color — accepts hex string '#rrggbb', array [r,g,b] (ints 0-255), or object {r,g,b}."),
                "visible": {"type": "boolean", "description": "Object visibility (default true)."},
            },
            "required": ["curveIds"]
        }
    ),
    Tool(
        name="rhino_curve_boolean_difference",
        description=(
            "Boolean DIFFERENCE of 2 closed planar curves (curveA minus "
            "curveB). Typed Phase 2 route (POST /curve/boolean with "
            "operation='difference'). Uses "
            "Curve.CreateBooleanDifference(curveA, curveB, tol) — pair "
            "form; the 1-minuend + N-subtractor overload is deferred. "
            "curveIds must be length exactly 2; element 0 is the minuend, "
            "element 1 is the subtractor. Plural-contract response. Fully "
            "erased cases (minuend entirely inside subtractor) surface "
            "as operation_failed per plural-contract atomicity."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "curveIds": {
                    "type": "array",
                    "items": {"type": "string"},
                    "minItems": 2,
                    "maxItems": 2,
                    "description": "Exactly 2 closed planar curve GUIDs: [minuend, subtractor].",
                },
                "tolerance": {
                    "type": "number",
                    "description": "Boolean tolerance (default doc.ModelAbsoluteTolerance). Must be > 0.",
                },
                "name": {"type": "string", "description": "Object name (applied to every output curve)."},
                "layer": {"type": "string", "description": "Layer path (must exist in document)."},
                "color": _color_schema("Object color — accepts hex string '#rrggbb', array [r,g,b] (ints 0-255), or object {r,g,b}."),
                "visible": {"type": "boolean", "description": "Object visibility (default true)."},
            },
            "required": ["curveIds"]
        }
    ),
    Tool(
        name="rhino_curve_boolean_intersection",
        description=(
            "Boolean INTERSECTION of 2 closed planar curves. Typed Phase 2 "
            "route (POST /curve/boolean with operation='intersection'). "
            "Uses Curve.CreateBooleanIntersection(curveA, curveB, tol). "
            "curveIds must be length exactly 2 (no N-way intersection "
            "factory exists). Plural-contract response. Disjoint inputs "
            "(no overlap) surface as operation_failed per plural-contract "
            "atomicity — the response contract does not accept empty "
            "{objects: []} success envelopes."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "curveIds": {
                    "type": "array",
                    "items": {"type": "string"},
                    "minItems": 2,
                    "maxItems": 2,
                    "description": "Exactly 2 closed planar curve GUIDs.",
                },
                "tolerance": {
                    "type": "number",
                    "description": "Boolean tolerance (default doc.ModelAbsoluteTolerance). Must be > 0.",
                },
                "name": {"type": "string", "description": "Object name (applied to every output curve)."},
                "layer": {"type": "string", "description": "Layer path (must exist in document)."},
                "color": _color_schema("Object color — accepts hex string '#rrggbb', array [r,g,b] (ints 0-255), or object {r,g,b}."),
                "visible": {"type": "boolean", "description": "Object visibility (default true)."},
            },
            "required": ["curveIds"]
        }
    ),
    Tool(
        name="rhino_annotation_text",
        description=(
            "Create a 2D text annotation with strict attribute handling. Typed "
            "Phase 2 route (POST /annotation/text) — prefer over legacy "
            "/create?type=TEXT. Preserves annotation-level typography "
            "overrides (font, bold, italic, height) via the native "
            "ON_Text::SetAnnotation* setter family; the response payload "
            "echoes the EFFECTIVE applied typography (so font-fallback "
            "cases are observable without a follow-up read). Unknown "
            "layer / unparseable color / non-boolean visible surface as "
            "structured invalid_input."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "text": {"type": "string", "description": "Annotation text (non-empty)."},
                "point": _point3_schema("Insertion point [x, y, z] in world coordinates (default [0, 0, 0])."),
                "height": {"type": "number", "description": "Text height (> 0, default 1.0)."},
                "font": {"type": "string", "description": "Font family name (default 'Arial'). Falls back to document default if unavailable."},
                "bold": {"type": "boolean", "description": "Bold weight (default false)."},
                "italic": {"type": "boolean", "description": "Italic style (default false)."},
                "name": {"type": "string", "description": "Object name."},
                "layer": {"type": "string", "description": "Layer path (must exist in document)."},
                "color": {"type": "string", "description": "Object color (e.g. '255,128,0' or '#ff8000')."},
                "visible": {"type": "boolean", "description": "Object visibility (default true)."},
            },
            "required": ["text"]
        }
    ),
    Tool(
        name="rhino_annotation_dot",
        description=(
            "Create a text dot (camera-facing text label anchored at a "
            "point). Typed Phase 2 route (POST /annotation/dot). Note: "
            "text dots are NOT annotations in the SDK sense — they are "
            "ON_Geometry with their own ObjectType (ON::text_dot); the "
            "response therefore has no annotationType field. The "
            "snapshot's top-level `type` field is 'TextDot'. Response "
            "echoes the EFFECTIVE applied text, secondaryText, "
            "heightInPoints, and fontFace (read from the live dot, not "
            "request params). Height is in INTEGER POINTS (screen-"
            "relative), not world-space height."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "text": {"type": "string", "description": "Primary dot text (non-empty)."},
                "location": _point3_schema("Dot center point [x,y,z] (exactly 3 numbers)."),
                "secondaryText": {
                    "type": "string",
                    "description": "Optional secondary text shown on hover/click in the Rhino UI.",
                },
                "heightInPoints": {
                    "type": "integer",
                    "description": "Text height in integer points (JSON integer only — floats including 24.0 are rejected). Minimum 3, default 14.",
                    "minimum": 3,
                },
                "fontFace": {
                    "type": "string",
                    "description": "Font face name. Default is 'Arial' (observed Rhino 8 runtime; SDK header is ambiguous between 'Arial' and 'Arial Bold' but the actual default returned by ON_TextDot is 'Arial').",
                },
                "name": {"type": "string"},
                "layer": {"type": "string", "description": "Layer path (must exist)."},
                "color": {"type": "string"},
                "visible": {"type": "boolean"},
            },
            "required": ["text", "location"]
        }
    ),
    Tool(
        name="rhino_annotation_leader",
        description=(
            "Create a leader annotation (text label + polyline pointing "
            "at an annotated location). Typed Phase 2 route (POST "
            "/annotation/leader). First point in `points` is the arrow "
            "tip; last point is the text anchor; intermediate points "
            "form polyline bends. Produces ON::AnnotationType::Leader "
            "(wire: 'Leader'). "
            "The leader is constructed with ON_Plane::World_xy as the "
            "text/dim-style orientation plane. Input Z behavior in the "
            "resulting geometry is SDK-governed and not part of Rook's "
            "contract (the SDK docstring suggests points are projected "
            "to the plane, but empirical behavior preserves input Z). "
            "For explicit 3D or non-axis-aligned leader planes, file a "
            "feature request for a `plane` parameter. "
            "No measuredValue field — leaders have no dimensioned "
            "numeric quantity."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "text": {"type": "string", "description": "Leader text (non-empty)."},
                "points": _point3_list_schema(
                    "Polyline points [[x,y,z], ...] — first is arrow tip, last is text anchor. Minimum 2 points. Input Z behavior in the resulting geometry is SDK-governed, not pinned by Rook's contract.",
                    min_items=2,
                ),
                "name": {"type": "string"},
                "layer": {"type": "string", "description": "Layer path (must exist)."},
                "color": {"type": "string"},
                "visible": {"type": "boolean"},
            },
            "required": ["text", "points"]
        }
    ),
    Tool(
        name="rhino_annotation_dim_angle",
        description=(
            "Create an angular dimension between two rays from a common "
            "vertex. Typed Phase 2 route (POST /annotation/dim-angle). "
            "3-point contract: center (vertex) + start (endpoint of first "
            "ray) + end (endpoint of second ray) + point (interior of the "
            "angular dim arc — REQUIRED). Produces "
            "ON::AnnotationType::Angular3pt (wire: 'Angular3ptDimension'). "
            "`point` is load-bearing for numeric measurement, not just "
            "visual placement: placing `point` inside the principal span "
            "returns the principal angle; placing it inside the reflex "
            "span returns the reflex angle (360° - principal). "
            "measuredValue is in DEGREES, sourced from the SDK's "
            "Measurement() accessor."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "center": _point3_schema("Angle vertex [x,y,z] (exactly 3 numbers)."),
                "start": _point3_schema("Endpoint of first extension ray [x,y,z]. Must differ from center."),
                "end": _point3_schema("Endpoint of second extension ray [x,y,z]. Must differ from center."),
                "point": _point3_schema("Interior point of the angular dim arc [x,y,z]. Load-bearing: selects which span (principal or reflex) the SDK measures. Principal-span point returns the principal angle; reflex-span point returns 360° - principal."),
                "name": {"type": "string"},
                "layer": {"type": "string", "description": "Layer path (must exist)."},
                "color": {"type": "string"},
                "visible": {"type": "boolean"},
            },
            "required": ["center", "start", "end", "point"]
        }
    ),
    Tool(
        name="rhino_annotation_dim_radius",
        description=(
            "Create a radial dimension measuring the radius of an arc "
            "or circle curve. Typed Phase 2 route (POST /annotation/dim-radius). "
            "Produces ON::AnnotationType::Radius (wire: 'RadialDimension'). "
            "Input is a curveId referring to an existing arc or closed-circle "
            "curve object. Response echoes annotationType and measuredValue "
            "(the arc radius, from extracted geometry — never PlainText-parsed)."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "curveId": {"type": "string", "description": "GUID of an existing arc or circle curve object."},
                "point": _point3_schema("Dim leader text position [x,y,z] (exactly 3 numbers, default = arc midpoint)."),
                "name": {"type": "string", "description": "Object name."},
                "layer": {"type": "string", "description": "Layer path (must exist)."},
                "color": {"type": "string", "description": "Object color (e.g. '255,128,0' or '#ff8000')."},
                "visible": {"type": "boolean", "description": "Object visibility (default true)."},
            },
            "required": ["curveId"]
        }
    ),
    Tool(
        name="rhino_annotation_dim_diameter",
        description=(
            "Create a diameter dimension on an arc or circle curve. Typed "
            "Phase 2 route (POST /annotation/dim-diameter). Sibling to "
            "rhino_annotation_dim_radius — same input shape, differs only "
            "by the produced AnnotationType (Diameter instead of Radius) "
            "and measuredValue (2·radius)."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "curveId": {"type": "string", "description": "GUID of an existing arc or circle curve object."},
                "point": _point3_schema("Dim leader text position [x,y,z] (exactly 3 numbers, default = arc midpoint)."),
                "name": {"type": "string", "description": "Object name."},
                "layer": {"type": "string", "description": "Layer path (must exist)."},
                "color": {"type": "string", "description": "Object color."},
                "visible": {"type": "boolean", "description": "Object visibility (default true)."},
            },
            "required": ["curveId"]
        }
    ),
    Tool(
        name="rhino_annotation_dim_aligned",
        description=(
            "Create an ALIGNED dimension between two points. Typed Phase 2 "
            "route (POST /annotation/dim-aligned). ALIGNED "
            "(AnnotationType::Aligned) measures the direct Euclidean "
            "distance between start and end, with the dim plane tilting "
            "to match the start→end direction — contrast with LINEAR "
            "(rhino_annotation_dim_linear), which measures the projection "
            "onto a user direction. A dim between [0,0,0] and [10,5,0] "
            "returns ~11.18 (slant), not 10.0. Response echoes "
            "annotationType and measuredValue = (end - start).Length()."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "start": _point3_schema("Start point [x,y,z] (exactly 3 numbers)."),
                "end": _point3_schema("End point [x,y,z] (exactly 3 numbers). Must be distinct from start."),
                "offset": {
                    "type": "number",
                    "description": "Perpendicular offset of the dim line from the start-end midpoint. Sign selects which side.",
                },
                "name": {"type": "string", "description": "Object name."},
                "layer": {"type": "string", "description": "Layer path (must exist)."},
                "color": {"type": "string", "description": "Object color (e.g. '255,128,0' or '#ff8000')."},
                "visible": {"type": "boolean", "description": "Object visibility (default true)."},
            },
            "required": ["start", "end", "offset"]
        }
    ),
    Tool(
        name="rhino_annotation_dim_linear",
        description=(
            "Create a LINEAR dimension between two points, measured along "
            "a user-specified projection direction. Typed Phase 2 route "
            "(POST /annotation/dim-linear) — prefer over legacy "
            "/create?type=DIMENSION_LINEAR. LINEAR (AnnotationType::Rotated) "
            "measures the PROJECTED distance of (end - start) onto the "
            "direction vector — contrast with ALIGNED, which measures "
            "the direct Euclidean distance. Response echoes "
            "annotationType (read back from the live object) and "
            "measuredValue (the projection used to build the dim, NOT "
            "parsed from presentation text)."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "start": _point3_schema("Start point [x,y,z] (exactly 3 numbers)."),
                "end": _point3_schema("End point [x,y,z] (exactly 3 numbers). Must be distinct from start."),
                "offset": {
                    "type": "number",
                    "description": "Perpendicular offset of the dim line from the start-end midpoint in the dim plane. Sign selects which side.",
                },
                "direction": _vector3_schema("Projection direction [x,y,z] (exactly 3 numbers, default [1,0,0] world X). Must be non-zero."),
                "name": {"type": "string", "description": "Object name."},
                "layer": {"type": "string", "description": "Layer path (must exist)."},
                "color": {"type": "string", "description": "Object color (e.g. '255,128,0' or '#ff8000')."},
                "visible": {"type": "boolean", "description": "Object visibility (default true)."},
            },
            "required": ["start", "end", "offset"]
        }
    ),
    Tool(
        name="rhino_usertext_object_set",
        description=(
            "Write user strings (arbitrary key/value metadata) on a "
            "document object's attributes. Typed Phase 2 route (POST "
            "/usertext/object-set). Required: id (uuid of an existing "
            "object), userStrings (JSON object of {string: "
            "non-empty-string} pairs). "
            "Empty-string values ARE REJECTED with invalid_input — "
            "OpenNURBS treats attribute SetUserString(k, \"\") as a "
            "delete sentinel, so callers must explicitly use "
            "/usertext/object-delete (rhino_usertext_object_delete) "
            "to remove a key. Non-string values (number, null, "
            "nested object) are also rejected with a key-specific "
            "invalid_input message ('userStrings[\\'foo\\'] must "
            "be a string'); this diverges from the lax legacy "
            "block-handler path, which silently coerces non-strings "
            "to empty strings. "
            "Empty userStrings ({}) is an idempotent no-op that "
            "returns the current map without opening an undo record. "
            "Response: {id, userStrings: {...}} — the FULL "
            "post-mutation map, read back from persisted attributes "
            "(not a synthesis of the request body), so callers see "
            "keys set by prior calls without a follow-up read. "
            "Does NOT accept attribute-bundle inputs (name / layer / "
            "color / visible); this route mutates the user-string "
            "store only."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "id": {
                    "type": "string",
                    "description": "GUID of an existing document object.",
                },
                "userStrings": {
                    "type": "object",
                    "description": "Key/value pairs to write. Values MUST be NON-EMPTY strings — non-string values are rejected with invalid_input, and empty strings are also rejected (OpenNURBS treats attrs.SetUserString(k, \"\") as a delete sentinel; use rhino_usertext_object_delete to remove keys). Empty object {} at the top level is an idempotent no-op.",
                    "additionalProperties": {"type": "string", "minLength": 1},
                },
            },
            "required": ["id", "userStrings"],
        },
    ),
    Tool(
        name="rhino_usertext_object_get",
        description=(
            "Read all user strings on a document object's attributes. "
            "Typed Phase 2 route (POST /usertext/object-get). Required: "
            "id (uuid of an existing object). Response: {id, "
            "userStrings: {...}} — returns an empty object {} if the "
            "object has no user strings set. Key enumeration order is "
            "SDK-governed and not guaranteed stable across Rhino "
            "versions. Unknown object id surfaces as structured "
            "not_found."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "id": {
                    "type": "string",
                    "description": "GUID of an existing document object.",
                },
            },
            "required": ["id"],
        },
    ),
    Tool(
        name="rhino_usertext_document_set",
        description=(
            "Write user strings (arbitrary key/value metadata) on the "
            "active document. Typed Phase 2 route (POST "
            "/usertext/document-set). Required: userStrings (JSON "
            "object of {string: non-empty-string} pairs). No `id` "
            "field (document-level scope). "
            "Empty-string values ARE REJECTED with invalid_input — "
            "OpenNURBS treats pDoc->SetUserString(k, \"\") as a "
            "delete sentinel at the document level (empirically "
            "confirmed 2026-04-19), so callers must explicitly use "
            "/usertext/document-delete (rhino_usertext_document_delete) "
            "to remove a key. Non-string values are rejected with a "
            "key-specific invalid_input message. "
            "Empty userStrings ({}) is an idempotent no-op that "
            "returns the current map without opening an undo record. "
            "Response: {userStrings: {...}} — the FULL post-mutation "
            "map read back from pDoc->GetUserStringKeys (no `id` "
            "field, per plan acceptance gate #2). "
            "Reserved-prefix denylist (WRITES ONLY): keys whose "
            "prefix is reserved — currently 'RookBlock::' (owned by "
            "block-definition metadata; use /block/user-strings "
            "instead) — are rejected with the route-local error "
            "code `reserved_namespace`. Rejection is WHOLESALE: a "
            "mixed map containing any reserved-prefix key does NOT "
            "write the allowed keys either. Reads (/usertext/"
            "document-get, /usertext/object-get) are unrestricted "
            "so operators can inspect reserved keys for diagnostics."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "userStrings": {
                    "type": "object",
                    "description": "Key/value pairs to write on the active document. Values MUST be NON-EMPTY strings. Keys starting with reserved prefixes (currently 'RookBlock::') are rejected with reserved_namespace. Empty object {} at the top level is an idempotent no-op.",
                    "additionalProperties": {"type": "string", "minLength": 1},
                },
            },
            "required": ["userStrings"],
        },
    ),
    Tool(
        name="rhino_usertext_document_get",
        description=(
            "Read all user strings on the active document. Typed "
            "Phase 2 route (POST /usertext/document-get). No input "
            "fields required (document-level scope). Response: "
            "{userStrings: {...}} — all keys, including any with "
            "reserved prefixes (reads are unrestricted so operators "
            "can inspect reserved namespaces for diagnostics). "
            "Returns an empty object {} if the document has no user "
            "strings set. Key enumeration order is SDK-governed and "
            "not guaranteed stable across Rhino versions. No `id` "
            "field (document-level scope)."
        ),
        inputSchema={
            "type": "object",
            "properties": {},
        },
    ),
    Tool(
        name="rhino_usertext_object_delete",
        description=(
            "Remove user-string keys from an object's attribute "
            "user-string store. Typed Phase 2 route (POST "
            "/usertext/object-delete). Closes the last missing verb "
            "in the usertext family — complements /usertext/object-set "
            "and /usertext/object-get. Idempotent: deleting a key that "
            "doesn't exist is a success with that key absent from "
            "`deletedKeys`. Duplicate keys in the request are silently "
            "deduplicated, preserving first-seen order in the "
            "`deletedKeys` audit. Empty keys array [] is an idempotent "
            "no-op. Response: {id, userStrings: {...post-state...}, "
            "deletedKeys: [...]} where `deletedKeys` lists the requested "
            "keys that were actually present pre-mutation (derived "
            "from pre/post state diff, not SDK return values)."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "id": {
                    "type": "string",
                    "description": "GUID of the object whose user strings to delete.",
                },
                "keys": {
                    "type": "array",
                    "items": {"type": "string", "minLength": 1},
                    "description": "Array of user-string key names to delete. Duplicates deduplicated silently, preserving first-seen order. Empty array is an idempotent no-op.",
                },
            },
            "required": ["id", "keys"],
        },
    ),
    Tool(
        name="rhino_usertext_document_delete",
        description=(
            "Remove user-string keys from the active document's user-"
            "string store. Typed Phase 2 route (POST "
            "/usertext/document-delete). No `id` field (document-level "
            "scope). Idempotent, deduplicated, and empty-array-no-op "
            "semantics match /usertext/object-delete. "
            "Reserved-prefix denylist GATES WRITES here: keys with a "
            "reserved prefix (e.g. RookBlock::*) are rejected "
            "WHOLESALE with `reserved_namespace` — NO keys are "
            "deleted when any reserved-prefix key is in the request. "
            "The error message anchors callers at the sanctioned "
            "delete surface (for RookBlock::*: use /block/user-strings "
            "with action=delete). Reads at both levels remain "
            "unrestricted for operator diagnostics."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "keys": {
                    "type": "array",
                    "items": {"type": "string", "minLength": 1},
                    "description": "Array of document user-string key names to delete. Duplicates deduplicated silently, preserving first-seen order. Empty array is an idempotent no-op. Reserved-prefix keys (e.g. RookBlock::*) trigger wholesale rejection.",
                },
            },
            "required": ["keys"],
        },
    ),
    Tool(
        name="rhino_array_linear",
        description=(
            "Array objects along a direction vector. Typed Phase 1 route "
            "(POST /array/linear). Atomic mode: one undo record plus "
            "server-side rollback on mid-loop failure. Count includes the "
            "source object, so count=5 produces 4 new copies."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "ids": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Source object GUIDs (min 1)",
                    "minItems": 1,
                },
                "direction": _vector3_schema("Direction vector [x, y, z] (must be non-zero)"),
                "spacing": {"type": "number", "description": "Distance between copies (> 0)"},
                "count": {"type": "integer", "description": "Total copies including source (>= 1)"},
            },
            "required": ["ids", "direction", "spacing", "count"]
        }
    ),
    Tool(
        name="rhino_array_rectangular",
        description=(
            "Array objects in an X/Y(/Z) grid aligned to the active viewport's "
            "CPlane at dispatch. Typed Phase 1 route (POST /array/rectangular). "
            "Atomic mode with rollback on failure. Axis counts are total-"
            "including-source. Success responses echo planeUsed."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "ids": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Source object GUIDs (min 1)",
                    "minItems": 1,
                },
                "xCount": {"type": "integer", "description": "Total X cells including source (>= 1)"},
                "yCount": {"type": "integer", "description": "Total Y cells including source (>= 1)"},
                "zCount": {"type": "integer", "description": "Total Z cells including source (>= 1, default 1)"},
                "xSpacing": {"type": "number", "description": "> 0 when xCount > 1"},
                "ySpacing": {"type": "number", "description": "> 0 when yCount > 1"},
                "zSpacing": {"type": "number", "description": "> 0 when zCount > 1"},
            },
            "required": ["ids", "xCount", "yCount", "xSpacing", "ySpacing"]
        }
    ),
    Tool(
        name="rhino_array_polar",
        description=(
            "Polar (rotational) array around a center + axis. Typed Phase 1 route "
            "(POST /array/polar). Atomic mode with rollback on failure. count is "
            "total-including-source (count=6 produces 5 new copies). angle is the "
            "total sweep in degrees (default 360); negative angles reverse the "
            "sweep direction. ±360 are treated as full circle (step = angle/count) "
            "to avoid collision at the source position; partial sweeps use "
            "angle/(count-1) so the last copy lands at the angle position. "
            "axis defaults to world [0,0,1] (no CPlane dependency). rotate=false "
            "preserves source orientation: copies orbit each source's tight "
            "bounding-box center without re-orienting. With rotate=false a source "
            "without a bounding box is refused with bbox_unavailable before anything is "
            "copied, one that cannot be read in full with bbox_incomplete, and "
            "bboxInexactObjects lists sources whose center came from a larger, "
            "inexact box. count=1 short-circuits "
            "the copy loop after source pre-flight (bogus uuids still surface "
            "as not_found at count=1)."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "ids": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Source object GUIDs (min 1)",
                    "minItems": 1,
                },
                "center": _point3_schema("Rotation center [x, y, z]"),
                "axis": _vector3_schema("Rotation axis direction [x, y, z], default world Z [0,0,1]"),
                "count": {"type": "integer", "description": "Total copies including source (>= 1)"},
                "angle": {"type": "number", "description": "Total sweep in degrees (default 360). Negative reverses direction."},
                "rotate": {"type": "boolean", "description": "If true (default), each copy is re-oriented to its angular position. If false, copies orbit the bounding-box center and keep source orientation."},
            },
            "required": ["ids", "center", "count"]
        }
    ),
    Tool(
        name="rhino_extrude",
        description="Extrude a curve or surface along a direction.",
        inputSchema={
            "type": "object",
            "properties": {
                "type": {"type": "string", "const": "EXTRUSION"},
                "curveId": {"type": "string", "description": "Curve GUID to extrude"},
                "direction": _vector3_schema("Extrusion direction [x, y, z]"),
                "distance": {"type": "number", "description": "Extrusion distance"},
                "cap": {"type": "boolean", "description": "Cap ends if curve is closed (default true)"},
                "name": {"type": "string", "description": "Object name"},
                "layer": {"type": "string", "description": "Layer path"}
            },
            "required": ["curveId"]
        }
    ),
    Tool(
        name="rhino_import",
        description="Import a file into Rhino (supports 3dm, obj, stl, dwg, dxf, step, iges).",
        inputSchema={
            "type": "object",
            "properties": {
                "path": {"type": "string", "description": "File path to import"},
                "targetLayer": {"type": "string", "description": "Layer to place imported objects"}
            },
            "required": ["path"]
        }
    ),
    Tool(
        name="rhino_export",
        description="Export objects to a file (supports 3dm, obj, stl, dwg, dxf, step, iges).",
        inputSchema={
            "type": "object",
            "properties": {
                "path": {"type": "string", "description": "File path to export to"},
                "ids": {"type": "array", "items": {"type": "string"}, "description": "Object GUIDs to export (optional)"},
                "selection": {"type": "boolean", "description": "Export selected objects (default false)"}
            },
            "required": ["path"]
        }
    ),
    Tool(
        name="rhino_group",
        description="Create a group from objects.",
        inputSchema={
            "type": "object",
            "properties": {
                "ids": {"type": "array", "items": {"type": "string"}, "description": "Object GUIDs to group"},
                "name": {"type": "string", "description": "Group name"}
            },
            "required": ["ids"]
        }
    ),
)
