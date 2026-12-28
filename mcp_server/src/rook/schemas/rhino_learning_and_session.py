"""Rhino command-learning, gumball, and interactive prompt schemas."""

from __future__ import annotations

from mcp.types import Tool

from ._common import _point3_schema, _vector3_schema


RHINO_LEARNING_TOOLS: tuple[Tool, ...] = (
        Tool(
            name="rhino_command_observations",
            description="""Query stored command observations.

Use this to see what commands have been learned and their patterns.

Returns statistics about observed commands, or detailed observations for a specific command.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "command": {
                        "type": "string",
                        "description": "Specific command to query (e.g., '_Box'). If omitted, returns stats for all commands."
                    }
                },
                "required": []
            }
        ),
        Tool(
            name="rhino_command_experiment",
            description="""Experiment with multiple command variations to learn syntax.

Tries multiple variations of a command and records observations for each.
Useful for discovering which parameter formats work.

Example:
{
    "command": "_Box",
    "variations": [
        "_-Box 0,0,0 10,10,0 _Enter",
        "_-Box _Center 5,5,0 10,10,0 _Enter",
        "_-Box _Diagonal 0,0,0 10,10,10"
    ],
    "intent": "learn box command modes"
}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "command": {
                        "type": "string",
                        "description": "Base command name (e.g., '_Box')"
                    },
                    "variations": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "List of full command strings to try"
                    },
                    "intent": {
                        "type": "string",
                        "description": "What you're trying to learn"
                    }
                },
                "required": ["command", "variations"]
            }
        ),
        Tool(
            name="rhino_command_queue",
            description="""Get the prioritized queue of Rhino commands to learn.

Returns a list of commands organized by priority, showing:
- Command name
- Suggested variations to try
- Whether the command requires selection
- How many observations we already have
- Whether knowledge has been consolidated

Use this to systematically learn Rhino command syntax patterns.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "priority": {
                        "type": "string",
                        "description": "Filter by priority level (e.g., 'priority_1_primitives')"
                    }
                },
                "required": []
            }
        ),
        Tool(
            name="rhino_command_consolidate",
            description="""Consolidate observations into reusable command knowledge using DSPy.

Takes all observations for a command and uses DSPy to:
1. Extract dialogue patterns from raw command history
2. Identify command modes (corner, center, diagonal, etc.)
3. Generate syntax templates with placeholders
4. Document gotchas and preconditions

The consolidated knowledge is stored and used by MABWiser for intent-based selection.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "command": {
                        "type": "string",
                        "description": "Command to consolidate (e.g., '-Box'). If omitted, consolidates all."
                    }
                },
                "required": []
            }
        ),
        Tool(
            name="rhino_command_select",
            description="""Select the best Rhino command for a user intent using MABWiser.

Given a natural language intent, uses the trained MAB selector to choose:
- The best command for the task
- The best mode within that command
- The syntax to execute

Falls back to DSPy intent mapping if MAB has insufficient data.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "intent": {
                        "type": "string",
                        "description": "What you want to accomplish (e.g., 'create a box centered at origin')"
                    }
                },
                "required": ["intent"]
            }
        ),
        Tool(
            name="rhino_command_knowledge",
            description="""Query consolidated command knowledge.

Returns the learned patterns for a specific command or all commands, including:
- Description
- Available modes with syntax templates
- Options and their meanings
- Preconditions (selection requirements, etc.)
- Common gotchas to avoid""",
            inputSchema={
                "type": "object",
                "properties": {
                    "command": {
                        "type": "string",
                        "description": "Specific command to query (e.g., 'Box'). Omit for all commands."
                    }
                },
                "required": []
            }
        ),
    Tool(
        name="rhino_knowledge_query",
        description="Alias for rhino_command_knowledge. Query consolidated Rhino command knowledge by command name or list all known commands.",
        inputSchema={
            "type": "object",
            "properties": {
                "command": {
                    "type": "string",
                    "description": "Specific command to query (e.g., 'Box'). Omit for all commands."
                }
            },
            "required": []
        }
    ),
        Tool(
            name="rhino_command_knowledge_reload",
            description="""Reload command knowledge from disk.

Call this after external edits to the knowledge JSON file (knowledge/commands/command_knowledge.json).
The MCP server caches knowledge in memory, so edits to the JSON file won't take effect until reload.

Returns the number of command patterns loaded.""",
            inputSchema={
                "type": "object",
                "properties": {},
                "required": []
            }
        ),
        Tool(
            name="rhino_command_interactive_prompt",
            description="""Get the current command prompt without sending input.

Use to check what Rhino is currently asking for.""",
            inputSchema={
                "type": "object",
                "properties": {},
                "required": []
            }
        ),
        Tool(
            name="rhino_command_interactive_cancel",
            description="""Cancel any active command.

Use if you need to abort a command in progress.""",
            inputSchema={
                "type": "object",
                "properties": {},
                "required": []
            }
        ),
        Tool(
            name="rhino_analyze_prompt",
            description="""Analyze a Rhino command prompt to determine what geometry is needed.

Use this when a command fails because it needs pre-existing geometry.
Pass the prompt text (e.g., "Select curves to revolve") and get back:
- What geometry type is needed (curve, surface, solid, etc.)
- The command and inputs to create that geometry

Example:
{"prompt": "Select curves to revolve"}

Returns:
{
    "needs_geometry": true,
    "geometry_type": "curve",
    "creation_command": "_-Circle",
    "creation_inputs": ["0,0,0", "5"]
}

This uses the knowledge graph to find the best way to create the needed geometry.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "prompt": {
                        "type": "string",
                        "description": "The Rhino command prompt to analyze"
                    }
                },
                "required": ["prompt"]
            }
        ),
        Tool(
            name="rhino_prepare_geometry",
            description="""Create geometry needed for a command that requires selection.

Given a geometry type (curve, surface, solid, point, edge, mesh, any),
creates appropriate test geometry using learned command patterns.

Example:
{"geometry_type": "curve"}

This will create a simple curve (e.g., circle or line) that can then be
selected for commands like Revolve, Pipe, ExtrudeCrv, etc.

After calling this, use _SelLast to select the created geometry.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "geometry_type": {
                        "type": "string",
                        "description": "Type of geometry to create: curve, surface, solid, point, edge, mesh, any",
                        "enum": ["curve", "surface", "solid", "point", "edge", "mesh", "any"]
                    }
                },
                "required": ["geometry_type"]
            }
        ),
        Tool(
            name="rhino_subd_box",
            description="""Create a SubD box.

Example: {"origin": [0, 0, 0], "width": 10, "depth": 10, "height": 10, "xFaces": 2, "yFaces": 2, "zFaces": 2}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "origin": _point3_schema("Origin point [x, y, z] (default [0,0,0])"),
                    "width": {"type": "number", "description": "Width in X direction"},
                    "depth": {"type": "number", "description": "Depth in Y direction"},
                    "height": {"type": "number", "description": "Height in Z direction"},
                    "xFaces": {"type": "integer", "description": "Face divisions in X (default 2)"},
                    "yFaces": {"type": "integer", "description": "Face divisions in Y (default 2)"},
                    "zFaces": {"type": "integer", "description": "Face divisions in Z (default 2)"}
                },
                "required": ["width", "depth", "height"]
            }
        ),
        Tool(
            name="rhino_subd_sphere",
            description="""Create a SubD sphere.

Example: {"center": [0, 0, 0], "radius": 5, "divisions": 3}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "center": _point3_schema("Center point [x, y, z] (default [0,0,0])"),
                    "radius": {"type": "number", "description": "Sphere radius"},
                    "divisions": {"type": "integer", "description": "Subdivision level (default 3)"}
                },
                "required": ["radius"]
            }
        ),
        Tool(
            name="rhino_subd_cylinder",
            description="""Create a SubD cylinder.

Example: {"center": [0, 0, 0], "radius": 5, "height": 10, "circumferenceFaces": 8, "heightFaces": 1}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "center": _point3_schema("Base center point [x, y, z] (default [0,0,0])"),
                    "radius": {"type": "number", "description": "Cylinder radius"},
                    "height": {"type": "number", "description": "Cylinder height"},
                    "circumferenceFaces": {"type": "integer", "description": "Faces around circumference (default 8)"},
                    "heightFaces": {"type": "integer", "description": "Face divisions in height (default 1)"}
                },
                "required": ["radius", "height"]
            }
        ),
        Tool(
            name="rhino_subd_from_mesh",
            description="""Create a SubD from an existing mesh.

Example: {"meshId": "guid", "interpolateVertices": false}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "meshId": {"type": "string", "description": "GUID of mesh to convert"},
                    "interpolateVertices": {"type": "boolean", "description": "Interpolate mesh vertices (default false)"}
                },
                "required": ["meshId"]
            }
        ),
        Tool(
            name="rhino_subd_from_surface",
            description="""Create a SubD from a surface or brep.

Example: {"brepId": "guid", "method": "Pack"}

Methods: "Pack" (control net) or "Interpolate" """,
            inputSchema={
                "type": "object",
                "properties": {
                    "brepId": {"type": "string", "description": "GUID of surface/brep to convert"},
                    "method": {"type": "string", "description": "Conversion method: Pack or Interpolate (default Pack)"}
                },
                "required": ["brepId"]
            }
        ),
        Tool(
            name="rhino_subd_subdivide",
            description="""Subdivide a SubD to increase smoothness.

Example: {"subdId": "guid", "level": 1}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "subdId": {"type": "string", "description": "GUID of SubD to subdivide"},
                    "level": {"type": "integer", "description": "Number of subdivision levels (default 1)"}
                },
                "required": ["subdId"]
            }
        ),
        Tool(
            name="rhino_subd_crease",
            description="""Set edge creases on a SubD for sharper edges.

Example: {"subdId": "guid", "edgeIndices": [0, 1, 2], "crease": true}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "subdId": {"type": "string", "description": "GUID of SubD"},
                    "edgeIndices": {"type": "array", "items": {"type": "integer"}, "description": "Edge indices to modify"},
                    "crease": {"type": "boolean", "description": "True to add crease, false to remove (default true)"}
                },
                "required": ["subdId", "edgeIndices"]
            }
        ),
        Tool(
            name="rhino_subd_to_brep",
            description="""Convert a SubD to a NURBS Brep.

Example: {"subdId": "guid", "packFaces": false}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "subdId": {"type": "string", "description": "GUID of SubD to convert"},
                    "packFaces": {"type": "boolean", "description": "Pack faces for efficiency (default false)"}
                },
                "required": ["subdId"]
            }
        ),
        Tool(
            name="rhino_subd_to_mesh",
            description="""Convert a SubD to a mesh.

Example: {"subdId": "guid", "density": 1}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "subdId": {"type": "string", "description": "GUID of SubD to convert"},
                    "density": {"type": "integer", "description": "Mesh density 0-5 (default 1)"}
                },
                "required": ["subdId"]
            }
        ),
        Tool(
            name="rhino_mesh_from_brep",
            description="""Create a mesh from a Brep/Surface.

Example: {"brepId": "guid", "density": 0.5}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "brepId": {"type": "string", "description": "Brep GUID to mesh"},
                    "density": {"type": "number", "description": "Mesh density (default 0.5)"},
                    "minEdgeLength": {"type": "number", "description": "Minimum edge length"},
                    "maxEdgeLength": {"type": "number", "description": "Maximum edge length"},
                    "jagged": {"type": "boolean", "description": "Allow jagged seams"},
                    "simple": {"type": "boolean", "description": "Use simple/minimal meshing"}
                },
                "required": ["brepId"]
            }
        ),
        Tool(
            name="rhino_mesh_box",
            description="""Create a mesh box.

Example: {"origin": [0, 0, 0], "width": 10, "depth": 10, "height": 10, "xCount": 2, "yCount": 2, "zCount": 2}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "origin": _point3_schema("Origin point [x, y, z] (default [0,0,0])"),
                    "width": {"type": "number", "description": "Width in X direction"},
                    "depth": {"type": "number", "description": "Depth in Y direction"},
                    "height": {"type": "number", "description": "Height in Z direction"},
                    "xCount": {"type": "integer", "description": "Subdivisions in X (default 1)"},
                    "yCount": {"type": "integer", "description": "Subdivisions in Y (default 1)"},
                    "zCount": {"type": "integer", "description": "Subdivisions in Z (default 1)"}
                },
                "required": ["width", "depth", "height"]
            }
        ),
        Tool(
            name="rhino_mesh_sphere",
            description="""Create a mesh sphere.

Example: {"center": [0, 0, 0], "radius": 5, "rings": 10, "segments": 10}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "center": _point3_schema("Center point [x, y, z] (default [0,0,0])"),
                    "radius": {"type": "number", "description": "Sphere radius"},
                    "rings": {"type": "integer", "description": "Number of rings (default 10)"},
                    "segments": {"type": "integer", "description": "Number of segments (default 10)"}
                },
                "required": ["radius"]
            }
        ),
        Tool(
            name="rhino_mesh_cylinder",
            description="""Create a mesh cylinder.

Example: {"center": [0, 0, 0], "radius": 5, "height": 10, "vertical": 10, "around": 20}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "center": _point3_schema("Base center point [x, y, z] (default [0,0,0])"),
                    "radius": {"type": "number", "description": "Cylinder radius"},
                    "height": {"type": "number", "description": "Cylinder height"},
                    "vertical": {"type": "integer", "description": "Vertical divisions (default 10)"},
                    "around": {"type": "integer", "description": "Divisions around circumference (default 20)"}
                },
                "required": ["radius", "height"]
            }
        ),
        Tool(
            name="rhino_mesh_cone",
            description="""Create a mesh cone.

Example: {"center": [0, 0, 0], "radius": 5, "height": 10, "vertical": 10, "around": 20}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "center": _point3_schema("Base center point [x, y, z] (default [0,0,0])"),
                    "radius": {"type": "number", "description": "Cone base radius"},
                    "height": {"type": "number", "description": "Cone height"},
                    "vertical": {"type": "integer", "description": "Vertical divisions (default 10)"},
                    "around": {"type": "integer", "description": "Divisions around circumference (default 20)"}
                },
                "required": ["radius", "height"]
            }
        ),
        Tool(
            name="rhino_mesh_boolean",
            description="""Boolean operations on meshes (union, difference, intersection).

Example: {"operation": "union", "meshIds": ["guid1", "guid2"], "deleteInputs": true}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "operation": {"type": "string", "description": "Boolean operation: union, difference, intersection"},
                    "meshIds": {"type": "array", "items": {"type": "string"}, "description": "Mesh GUIDs (at least 2)"},
                    "deleteInputs": {"type": "boolean", "description": "Delete input meshes (default true)"}
                },
                "required": ["operation", "meshIds"]
            }
        ),
        Tool(
            name="rhino_mesh_reduce",
            description="""Reduce the number of faces in a mesh.

Example: {"meshId": "guid", "targetCount": 1000, "accuracy": 5}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "meshId": {"type": "string", "description": "Mesh GUID to reduce"},
                    "targetCount": {"type": "integer", "description": "Target face count"},
                    "accuracy": {"type": "integer", "description": "Accuracy 1-10 (default 5)"}
                },
                "required": ["meshId", "targetCount"]
            }
        ),
        Tool(
            name="rhino_quad_remesh",
            description="""QuadRemesh a mesh for better topology.

Example: {"meshId": "guid", "targetQuadCount": 1000, "adaptive": true}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "meshId": {"type": "string", "description": "Mesh GUID to remesh"},
                    "targetQuadCount": {"type": "integer", "description": "Target quad count (default 1000)"},
                    "adaptive": {"type": "boolean", "description": "Use adaptive sizing (default true)"}
                },
                "required": ["meshId"]
            }
        ),
        Tool(
            name="rhino_mesh_repair",
            description="""Repair a mesh (fills holes, fixes normals, etc.).

Example: {"meshId": "guid", "fillHoles": true, "rebuildNormals": true}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "meshId": {"type": "string", "description": "Mesh GUID to repair"},
                    "fillHoles": {"type": "boolean", "description": "Fill holes (default true)"},
                    "rebuildNormals": {"type": "boolean", "description": "Rebuild normals (default true)"}
                },
                "required": ["meshId"]
            }
        ),
        Tool(
            name="rhino_mesh_smooth",
            description="""Smooth a mesh.

Example: {"meshId": "guid", "factor": 0.5, "iterations": 1}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "meshId": {"type": "string", "description": "Mesh GUID to smooth"},
                    "factor": {"type": "number", "description": "Smoothing factor 0-1 (default 0.5)"},
                    "iterations": {"type": "integer", "description": "Number of iterations (default 1)"}
                },
                "required": ["meshId"]
            }
        ),
        Tool(
            name="rhino_mesh_weld",
            description="""Weld mesh vertices together at angle threshold.

Example: {"meshId": "guid", "angle": 22.5}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "meshId": {"type": "string", "description": "Mesh GUID to weld"},
                    "angle": {"type": "number", "description": "Weld angle in degrees (default 22.5)"}
                },
                "required": ["meshId"]
            }
        ),
        Tool(
            name="rhino_mesh_unweld",
            description="""Unweld mesh vertices at angle threshold.

Example: {"meshId": "guid", "angle": 22.5}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "meshId": {"type": "string", "description": "Mesh GUID to unweld"},
                    "angle": {"type": "number", "description": "Unweld angle in degrees (default 22.5)"}
                },
                "required": ["meshId"]
            }
        ),
        Tool(
            name="rhino_curvature_curve",
            description="""Get curvature at a parameter on a curve.

Returns curvature vector, magnitude, radius of curvature, tangent, and point.

Example: {"curveId": "guid", "parameter": 0.5}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "curveId": {"type": "string", "description": "Curve GUID"},
                    "parameter": {"type": "number", "description": "Normalized parameter 0-1 along curve"}
                },
                "required": ["curveId", "parameter"]
            }
        ),
        Tool(
            name="rhino_curvature_surface",
            description="""Get curvature at a UV point on a surface.

Returns Gaussian curvature, mean curvature, principal curvatures (kappa1, kappa2), and directions.

Example: {"surfaceId": "guid", "u": 0.5, "v": 0.5}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "surfaceId": {"type": "string", "description": "Surface or single-face Brep GUID"},
                    "u": {"type": "number", "description": "Normalized U parameter 0-1"},
                    "v": {"type": "number", "description": "Normalized V parameter 0-1"}
                },
                "required": ["surfaceId", "u", "v"]
            }
        ),
        Tool(
            name="rhino_draft_angle",
            description="""Analyze draft angles on a brep relative to a pull direction.

Returns draft angle for each face (useful for mold design).

Example: {"brepId": "guid", "direction": [0, 0, 1]}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "brepId": {"type": "string", "description": "Brep GUID"},
                    "direction": _vector3_schema("Pull direction [x, y, z] (default [0,0,1])")
                },
                "required": ["brepId"]
            }
        ),
        Tool(
            name="rhino_closest_point",
            description="""Find the closest point on geometry to a test point.

Works with curves, surfaces, breps, and meshes, not with block instances.
On breps and extrusions it finds the closest point of the untrimmed surface behind each face,
so the result can lie in a hole or beyond a trimmed edge.

Example: {"id": "guid", "point": [5, 5, 5]}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "id": {"type": "string", "description": "Object GUID"},
                    "point": _point3_schema("Test point [x, y, z]")
                },
                "required": ["id", "point"]
            }
        ),
        Tool(
            name="rhino_curve_point_at",
            description="""Get point at a parameter on a curve.

Example: {"curveId": "guid", "parameter": 0.5}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "curveId": {"type": "string", "description": "Curve GUID"},
                    "parameter": {"type": "number", "description": "Normalized parameter 0-1 along curve"}
                },
                "required": ["curveId", "parameter"]
            }
        ),
        Tool(
            name="rhino_curve_tangent",
            description="""Get tangent vector at a parameter on a curve.

Example: {"curveId": "guid", "parameter": 0.5}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "curveId": {"type": "string", "description": "Curve GUID"},
                    "parameter": {"type": "number", "description": "Normalized parameter 0-1 along curve"}
                },
                "required": ["curveId", "parameter"]
            }
        ),
        Tool(
            name="rhino_curve_frame",
            description="""Get frame (plane) at a parameter on a curve.

Returns origin, X/Y/Z axes of the curve frame.

Example: {"curveId": "guid", "parameter": 0.5}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "curveId": {"type": "string", "description": "Curve GUID"},
                    "parameter": {"type": "number", "description": "Normalized parameter 0-1 along curve"}
                },
                "required": ["curveId", "parameter"]
            }
        ),
        Tool(
            name="rhino_surface_normal",
            description="""Get normal vector at a UV point on a surface.

Example: {"surfaceId": "guid", "u": 0.5, "v": 0.5}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "surfaceId": {"type": "string", "description": "Surface or single-face Brep GUID"},
                    "u": {"type": "number", "description": "Normalized U parameter 0-1"},
                    "v": {"type": "number", "description": "Normalized V parameter 0-1"}
                },
                "required": ["surfaceId", "u", "v"]
            }
        ),
        Tool(
            name="rhino_brep_edges",
            description="""Get edge information for a brep.

Returns edge count and details for each edge (start/end points, length, degree, valence).

Example: {"brepId": "guid"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "brepId": {"type": "string", "description": "Brep GUID"}
                },
                "required": ["brepId"]
            }
        ),
        Tool(
            name="rhino_brep_faces",
            description="""Get face information for a brep.

Returns face count and details for each face (area, centroid, normal, loop count).

Example: {"brepId": "guid"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "brepId": {"type": "string", "description": "Brep GUID"}
                },
                "required": ["brepId"]
            }
        ),
        Tool(
            name="rhino_brep_vertices",
            description="""Get vertex information for a brep.

Returns vertex count and details for each vertex (location, edge count).

Example: {"brepId": "guid"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "brepId": {"type": "string", "description": "Brep GUID"}
                },
                "required": ["brepId"]
            }
        ),
        Tool(
            name="rhino_is_closed",
            description="""Check if geometry is closed/solid.

Works with curves, breps, meshes, and SubD.

Example: {"id": "guid"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "id": {"type": "string", "description": "Object GUID"}
                },
                "required": ["id"]
            }
        ),
        Tool(
            name="rhino_is_valid",
            description="""Check if geometry is valid.

Returns validity status and validation log if invalid.

Example: {"id": "guid"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "id": {"type": "string", "description": "Object GUID"}
                },
                "required": ["id"]
            }
        ),
        Tool(
            name="rhino_learn_next",
            description="""Learn the next command from the learning roadmap.

Uses the Hybrid Investigator to:
1. Get the next unlearned command from the prioritized roadmap
2. Use DSPy to plan input sequences to try
3. Execute each sequence and capture dialogue
4. Consolidate learned knowledge into the knowledge store

Optional filters:
- phase: Limit to a specific phase (1-8)
- category: Limit to a specific category (e.g., "Primitives", "Curves")

Returns: Command learned, modes discovered, gotchas found, progress stats""",
            inputSchema={
                "type": "object",
                "properties": {
                    "phase": {
                        "type": "integer",
                        "description": "Optional phase filter (1-8)"
                    },
                    "category": {
                        "type": "string",
                        "description": "Optional category filter (e.g., 'Primitives', 'Curves')"
                    }
                },
                "required": []
            }
        ),
        Tool(
            name="rhino_learning_progress",
            description="""Get learning progress from the roadmap and knowledge store.

Returns:
- Total commands in roadmap
- Commands learned so far
- Percentage complete
- Current phase
- Knowledge store statistics (commands, modes, gotchas)

Use this to check progress and decide what to learn next.""",
            inputSchema={
                "type": "object",
                "properties": {},
                "required": []
            }
        ),
)


RHINO_GUMBALL_TOOLS: tuple[Tool, ...] = (
        Tool(
            name="rhino_gumball_activate",
            description="""Enable AI Gumball mode (persistent, like the built-in gumball).

When activated, the AI Gumball works just like Rhino's built-in gumball:
- Select any object → gumball appears automatically
- Drag handles to transform (translate, rotate, scale on any axis)
- Select a different object → gumball moves to new object
- Esc pauses drag mode (gumball stays visible); selecting new objects resumes it

Every drag is tracked with full metadata:
- Which handle was used (TranslateX, RotateZ, ScaleXY, etc.)
- Full transform matrix (delta + cumulative)
- Sub-object identity, copy operations, timing

This call returns immediately. Use rhino_gumball_status to check state
and rhino_gumball_history to retrieve recorded drags.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Object GUIDs to select before activating. If omitted, uses current selection."
                    }
                },
                "required": []
            }
        ),
    Tool(
        name="rhino_gumball_deactivate",
        description="""Disable AI Gumball mode. Removes the persistent gumball and stops tracking drags.""",
        inputSchema={
            "type": "object",
            "properties": {},
            "required": []
        }
    ),
        Tool(
            name="rhino_gumball_status",
            description="""Check AI Gumball state.

Returns:
- enabled: whether AI Gumball mode is on
- dragActive: whether user is currently in a drag session
- dragCount: number of drags in current session
- lastMode: last handle mode used (TranslateX, RotateZ, etc.)
- cumulativeTransform: accumulated transform matrix""",
            inputSchema={
                "type": "object",
                "properties": {},
                "required": []
            }
        ),
        Tool(
            name="rhino_gumball_history",
            description="""Get AI Gumball drag history from the current session.

Returns all AIGumball command records with full drag-level detail:
- Each drag's handle mode (TranslateX, RotateZ, etc.)
- Delta and cumulative transform matrices
- Copy operations, sub-object selections, timing

Use this to analyze user manual manipulations and learn from them.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "limit": {"type": "integer", "description": "Max AIGumball commands to return (default 20)"}
                },
                "required": []
            }
        ),
        Tool(
            name="rhino_gumball_align",
            description="""Set gumball alignment mode — controls which coordinate system the gumball axes follow.

Modes:
- "object" (default): Axes from bounding box (world-aligned)
- "world": World X/Y/Z axes at object centroid
- "cplane": Active construction plane axes at object centroid

Changes take effect immediately if a gumball is visible.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "mode": {"type": "string", "description": "Alignment mode: 'world', 'cplane', or 'object'", "enum": ["world", "cplane", "object"]}
                },
                "required": ["mode"]
            }
        ),
        Tool(
            name="rhino_gumball_extrude",
            description="""Programmatic extrude via gumball — extrude a face, curve, or single-face brep along a direction.

For face extrusion: creates extrusion tool from face boundary, boolean unions with original solid.
For curve extrusion: creates solid from curve profile.
If boolean union fails, extrusion is added as separate geometry.

All operations are undoable and recorded to session history.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "ids": {"type": "array", "items": {"type": "string"}, "description": "Object GUIDs to extrude"},
                    "direction": {"type": "array", "items": {"type": "number"}, "description": "Extrude direction [x, y, z] (default [0,0,1])"},
                    "distance": {"type": "number", "description": "Extrude distance (default 1.0)"},
                    "cap": {"type": "boolean", "description": "Cap closed extrusions (default true)"},
                    "faceIndex": {"type": "integer", "description": "Brep face index to extrude (-1 for auto, default -1)"}
                },
                "required": ["ids"]
            }
        ),
        Tool(
            name="rhino_gumball_cut",
            description="""Programmatic cut/boss via gumball — boolean subtract (cut) or add (boss) by extruding a face.

Positive distance = boss (outward, boolean union).
Negative distance = cut (inward, boolean difference).

The face boundary is extruded along the direction, then boolean operation is performed with the original solid.
All operations are undoable and recorded to session history.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "ids": {"type": "array", "items": {"type": "string"}, "description": "Object GUIDs to cut/boss"},
                    "direction": {"type": "array", "items": {"type": "number"}, "description": "Cut direction [x, y, z] (default [0,0,1])"},
                    "distance": {"type": "number", "description": "Cut distance (negative=cut, positive=boss, default -1.0)"},
                    "faceIndex": {"type": "integer", "description": "Brep face index for cut profile (default 0)"}
                },
                "required": ["ids"]
            }
        ),
        Tool(
            name="rhino_gumball_settings",
            description="""Get or set AI Gumball behavior settings.

Omitted fields are left unchanged. Returns current settings after any updates.

Settings:
- dragStrength: Drag sensitivity multiplier (0.01-10.0, default 1.0). Use 0.1 for fine control, 5.0 for coarse.
- autoReset: Reset gumball session tracking after each drag (default false).
- snapEnabled: Snap translations to grid increments (default false).
- snapTranslate: Translation snap increment in model units (default 1.0).
- alignment: Gumball alignment mode ('world', 'cplane', 'object').""",
            inputSchema={
                "type": "object",
                "properties": {
                    "dragStrength": {"type": "number", "description": "Drag sensitivity multiplier (0.01-10.0)"},
                    "autoReset": {"type": "boolean", "description": "Reset gumball session after each drag"},
                    "snapEnabled": {"type": "boolean", "description": "Enable translation grid snapping"},
                    "snapTranslate": {"type": "number", "description": "Translation snap increment"},
                    "alignment": {"type": "string", "description": "Alignment mode", "enum": ["world", "cplane", "object"]}
                },
                "required": []
            }
        ),
)
