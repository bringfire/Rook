"""Quarantined raw schemas for the 40 lifecycle-contained rc_* RoadCreator tools."""

from __future__ import annotations

from mcp.types import Tool

from ._common import _object_array_schema


RC_TOOLS_PART1: tuple[Tool, ...] = (
    Tool(
        name="rc_ping",
        description="Check that the RookRoads plugin is loaded and responsive.",
        inputSchema={"type": "object", "properties": {}, "required": []}
    ),
    Tool(
        name="rc_standards",
        description="List all Czech road categories (S6.5, S7.5, S9.5, D2×5.5, etc.) with half-width and divided-carriageway flag.",
        inputSchema={"type": "object", "properties": {}, "required": []}
    ),
    Tool(
        name="rc_roads",
        description="List all road names currently in the active Rhino document (reads RoadCreator layer hierarchy).",
        inputSchema={"type": "object", "properties": {}, "required": []}
    ),
        Tool(
            name="rc_clothoid",
            description="""Compute a clothoid (Euler spiral) transition curve.
Returns point array in local transition space, large tangent, shift, and xs.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "L": {"type": "number", "description": "Transition length (m)"},
                    "R": {"type": "number", "description": "End radius (m)"},
                },
                "required": ["L", "R"]
            }
        ),
    Tool(
        name="rc_cubic_parabola",
        description="Compute a cubic parabola transition curve. Same interface as rc_clothoid.",
        inputSchema={
            "type": "object",
            "properties": {
                "L": {"type": "number", "description": "Transition length (m)"},
                "R": {"type": "number", "description": "End radius (m)"},
            },
            "required": ["L", "R"]
        }
    ),
        Tool(
            name="rc_vertical_curve",
            description="""Compute a parabolic vertical curve (grade change).
Returns profile points, important points (ZZ/V/KZ), tangent length, and sag/crest flag.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "R": {"type": "number", "description": "Vertical curve radius (m)"},
                    "grade1": {"type": "number", "description": "Incoming grade (%)"},
                    "grade2": {"type": "number", "description": "Outgoing grade (%)"},
                    "vertexChainage": {"type": "number", "description": "Chainage of grade intersection (m)"},
                    "vertexElevation": {"type": "number", "description": "Elevation at grade intersection (m)"},
                },
                "required": ["R", "grade1", "grade2", "vertexChainage", "vertexElevation"]
            }
        ),
    Tool(
        name="rc_assemble_route",
        description="Combine horizontal alignment points with per-point elevations into a 3D route point array.",
        inputSchema={
            "type": "object",
            "properties": {
                "horizontalPoints": {
                    "type": "array",
                    "items": {"type": "object", "properties": {"x": {"type": "number"}, "y": {"type": "number"}, "z": {"type": "number"}}},
                    "description": "Horizontal alignment points"
                },
                "elevations": {
                    "type": "array",
                    "items": {"type": "number"},
                    "description": "Real-world elevation at each horizontal point"
                },
            },
            "required": ["horizontalPoints", "elevations"]
        }
    ),
        Tool(
            name="rc_cross_section",
            description="""Compute a road cross-section profile in local space (X=lateral offset, Y=elevation change).
Use rc_standards to get valid category codes.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "category": {"type": "string", "description": "Road category code (e.g. S95, D275)"},
                    "widening": {"type": "number", "description": "Extra lane widening for curves (m, default 0)"},
                    "crossfallStraight": {"type": "number", "description": "Crossfall on straight sections (%)"},
                    "crossfallCurve": {"type": "number", "description": "Crossfall on curved sections (%)"},
                    "curveDirection": {"type": "number", "description": "1=right curve, -1=left curve, 0=straight"},
                    "includeVerge": {"type": "boolean", "description": "Include verge/shoulder (default false)"},
                },
                "required": ["category", "crossfallStraight", "crossfallCurve", "curveDirection"]
            }
        ),
        Tool(
            name="rc_road_3d",
            description="""Generate a 3D road surface brep from a road's 3D route curve.
Two modes: profile mode (profileName or inline profile) or legacy category mode.
Profile mode uses RoadProfileDefinition to define the cross-section; rejects category and includeVerge.
Legacy mode uses road category code with explicit crossfall values.
Reads the route from the document (run RC_Assemble3DRoute first), sweeps cross-sections along it,
and adds the brep to the 'RoadCreator::<road>::3D Road' layer.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "road": {"type": "string", "description": "Road name (e.g. Road_1) — required in both modes"},
                    "profileName": {"type": "string", "description": "Profile mode: name of stored RC_RoadProfile"},
                    "profile": {"type": "object", "description": "Profile mode: inline RoadProfileDefinition JSON"},
                    "category": {"type": "string", "description": "Legacy mode: road category code (e.g. S 7.5). Rejected in profile mode."},
                    "crossfallStraight": {"type": "number", "description": "Crossfall on straights (%). Required in legacy mode, optional override in profile mode."},
                    "crossfallCurve": {"type": "number", "description": "Crossfall on curves (%). Required in legacy mode, optional override in profile mode."},
                    "includeVerge": {"type": "boolean", "description": "Legacy mode only: include verge (default false). Rejected in profile mode."},
                },
                "required": ["road"]
            }
        ),
        Tool(
            name="rc_extract_offsets",
            description="""Extract perpendicular offsets from a centerline curve to feature curves.
Samples at the arc-length midpoint of the centerline, measures perpendicular distance to each
feature curve, and determines left/right side. Returns observations with curveId, layer,
objectName, side, and offset — suitable for feeding into rc_build_profile as annotated observations.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "centerlineId": {"type": "string", "description": "GUID of the centerline curve"},
                    "curveIds": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "GUIDs of feature curves (curbs, bike lanes, ROW, etc.)"
                    },
                },
                "required": ["centerlineId", "curveIds"]
            }
        ),
)


RC_TOOLS_PART2: tuple[Tool, ...] = (
        Tool(
            name="rc_sidewalk_profile",
            description="""Compute a sidewalk + curb cross-section profile in local space.
Returns curb profile (3 points) and full profile including sidewalk (4 points).
Use to plan sidewalk dimensions before creating geometry.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "width": {"type": "number", "description": "Sidewalk width in meters (default 5.0)"},
                },
                "required": []
            }
        ),
        Tool(
            name="rc_roundabout_params",
            description="""Compute roundabout design parameters from outer diameter.
Returns standard lane width (Czech ČSN), inner island radius, apron info.
Standard lane widths are only available for diameters >= 25m. For smaller
diameters, you must supply laneWidth manually or the call will fail.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "outerDiameter": {"type": "number", "description": "Outer circle diameter in meters (14–50)"},
                    "laneWidth": {"type": "number", "description": "Manual lane width override (m). Required for diameters < 25m."},
                },
                "required": ["outerDiameter"]
            }
        ),
        Tool(
            name="rc_crossing_params",
            description="""Compute pedestrian crossing parameters — stripe count and rectangle dimensions.
Use to plan zebra crossings before creating geometry.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "crossingLength": {"type": "number", "description": "Crossing length across road (m)"},
                    "crossingWidth": {"type": "number", "description": "Crossing width along road (m, default 4.0)"},
                },
                "required": ["crossingLength"]
            }
        ),
        Tool(
            name="rc_guardrail_profile",
            description="""Get W-beam guardrail cross-section profile, post box dimensions, and bracket geometry.
Returns all profile points needed to construct guardrail geometry along a road edge.""",
            inputSchema={"type": "object", "properties": {}, "required": []}
        ),
        Tool(
            name="rc_pole_spacing",
            description="""Compute adaptive delineator pole spacing for a given curve radius.
Tighter curves get closer pole spacing per Czech standards. Returns spacing in meters.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "radius": {"type": "number", "description": "Local curve radius in meters"},
                },
                "required": ["radius"]
            }
        ),
    Tool(
        name="rc_concrete_barrier_profile",
        description="Get concrete barrier post profile points (corner coordinates of default post box).",
        inputSchema={"type": "object", "properties": {}, "required": []}
    ),
        Tool(
            name="rc_deltablok_profile",
            description="""Get DeltaBlok concrete barrier profile for a given variant.
Returns main profile, end-cap profile, and transition distance.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "variant": {
                        "type": "string",
                        "description": "DeltaBlok variant",
                        "enum": ["Blok80", "Blok100S", "Blok100", "Blok120"]
                    },
                },
                "required": []
            }
        ),
        Tool(
            name="rc_verge_profile",
            description="""Compute road verge (shoulder) profile points.
Default slope is 8% outward. Returns local-space profile for sweeping along road edge.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "width": {"type": "number", "description": "Verge width in meters"},
                    "slope": {"type": "number", "description": "Outward slope as decimal (default 0.08 = 8%)"},
                },
                "required": ["width"]
            }
        ),
        Tool(
            name="rc_slope_profile",
            description="""Compute embankment/cut slope profile with optional drainage ditch.
Returns profile points for earthworks planning. Use with rc_road_3d boundary curves.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "fillRatio": {"type": "number", "description": "Fill slope ratio as 1:n (e.g. 1.75)"},
                    "cutRatio": {"type": "number", "description": "Cut slope ratio as 1:n (e.g. 1.75)"},
                    "includeDitch": {"type": "boolean", "description": "Include drainage ditch (default false)"},
                    "ditchDepth": {"type": "number", "description": "Ditch depth in meters (default 0.4)"},
                    "ditchWidth": {"type": "number", "description": "Ditch width in meters (default 0.5)"},
                },
                "required": ["fillRatio", "cutRatio"]
            }
        ),
        Tool(
            name="rc_widening",
            description="""Compute lane widening for a given curve radius and road category.
Returns the extra width (m) to add per lane in curves per Czech standards.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "radius": {"type": "number", "description": "Curve radius in meters"},
                    "category": {"type": "string", "description": "Road category code (e.g. 'S 7.5')"},
                },
                "required": ["radius", "category"]
            }
        ),
        Tool(
            name="rc_terrain_profile",
            description="""Compute a longitudinal terrain profile from chainage + elevation arrays.
Returns profile points in exaggerated profile space (default 10:1 vertical) with reference datum.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "chainages": {
                        "type": "array", "items": {"type": "number"},
                        "description": "Chainage values along route (m)"
                    },
                    "elevations": {
                        "type": "array", "items": {"type": "number"},
                        "description": "Real-world elevation at each chainage (m)"
                    },
                    "exaggeration": {"type": "number", "description": "Vertical exaggeration factor (default 10)"},
                },
                "required": ["chainages", "elevations"]
            }
        ),
        Tool(
            name="rc_contour_levels",
            description="""Classify contour levels for an elevation range.
Returns each contour elevation with its type (Main10m, Secondary5m, Minor2m).
Use to plan contour line generation from terrain.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "minElevation": {"type": "number", "description": "Minimum terrain elevation (m)"},
                    "maxElevation": {"type": "number", "description": "Maximum terrain elevation (m)"},
                    "interval": {"type": "integer", "description": "Contour interval in whole meters (default 1). Must be a positive integer."},
                },
                "required": ["minElevation", "maxElevation"]
            }
        ),
        Tool(
            name="rc_validate_profile",
            description="""Validate an OffsetProfile JSON definition.
Parses the profile, returns name, feature count, and feature details. Use before
calling RC_StoreProfile to check for errors.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "profileJson": {"type": "string", "description": "OffsetProfile JSON string"},
                },
                "required": ["profileJson"]
            }
        ),
        Tool(
            name="rc_validate_style_set",
            description="""Validate a StyleSet JSON definition.
Parses the style set, returns name, style count, and style details. Use before
calling RC_StoreStyleSet to check for errors.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "styleSetJson": {"type": "string", "description": "StyleSet JSON string"},
                },
                "required": ["styleSetJson"]
            }
        ),
        Tool(
            name="rc_sidewalk",
            description="""Create a sidewalk with raised curb along a road edge curve.
Builds curb (0.2m height) and sidewalk surface by offsetting and lofting.
Provide curveId OR road + referencePoint to identify the edge curve.
referencePoint indicates which side of the curve to place the sidewalk.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "curveId": {"type": "string", "description": "GUID of the edge curve"},
                    "road": {"type": "string", "description": "Road name (e.g. Road_1) — requires referencePoint"},
                    "referencePoint": {
                        "type": "array", "items": {"type": "number"}, "minItems": 2, "maxItems": 3,
                        "description": "Point [x,y,z] indicating sidewalk side (canonical direction input)"
                    },
                    "side": {
                        "type": "string", "enum": ["left", "right"],
                        "description": "Expert override for offset direction (curveId mode only)"
                    },
                    "width": {"type": "number", "description": "Sidewalk width in meters (default 5.0, range 0.5-30.0)"},
                },
                "required": []
            }
        ),
        Tool(
            name="rc_guardrail",
            description="""Create a single-sided W-beam guardrail along a road edge.
Offsets curve, divides at 4m post spacing, places W-beam profiles and posts, lofts into beam.
Provide curveId OR road + referencePoint to identify the edge curve.
referencePoint indicates which side to offset the guardrail.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "curveId": {"type": "string", "description": "GUID of the edge curve"},
                    "road": {"type": "string", "description": "Road name — requires referencePoint"},
                    "referencePoint": {
                        "type": "array", "items": {"type": "number"}, "minItems": 2, "maxItems": 3,
                        "description": "Point [x,y,z] indicating guardrail side (canonical direction input)"
                    },
                    "side": {
                        "type": "string", "enum": ["left", "right"],
                        "description": "Expert override for offset direction (curveId mode only)"
                    },
                },
                "required": []
            }
        ),
        Tool(
            name="rc_crossing",
            description="""Create a pedestrian crossing by splitting a road surface and optionally adding zebra stripes.
Single atomic operation: splits road surface at crossing location, then iteratively splits the
crossing fragment into zebra stripes. Original surface is replaced.
Returns createdIds (all fragments) and replacedIds (original surface).""",
            inputSchema={
                "type": "object",
                "properties": {
                    "surfaceId": {"type": "string", "description": "GUID of the road surface (brep or surface)"},
                    "startPoint": {
                        "type": "array", "items": {"type": "number"}, "minItems": 2, "maxItems": 3,
                        "description": "Crossing start point [x,y,z] (one side of road)"
                    },
                    "endPoint": {
                        "type": "array", "items": {"type": "number"}, "minItems": 2, "maxItems": 3,
                        "description": "Crossing end point [x,y,z] (other side of road)"
                    },
                    "crossingWidth": {"type": "number", "description": "Width along road direction in meters (default 4.0)"},
                    "createZebra": {"type": "boolean", "description": "Add zebra stripe splitting (default true)"},
                },
                "required": ["surfaceId", "startPoint", "endPoint"]
            }
        ),
        Tool(
            name="rc_slopes",
            description="""Generate embankment/cut slopes along both road edges with optional drainage ditches.
Sweeps slope profiles along each edge, splits against terrain for fill/cut visibility.
No referencePoint/side needed — outward direction is auto-detected from opposite edge.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "terrainId": {"type": "string", "description": "GUID of terrain (brep, surface, or mesh)"},
                    "leftEdgeId": {"type": "string", "description": "GUID of left road edge curve"},
                    "rightEdgeId": {"type": "string", "description": "GUID of right road edge curve"},
                    "fillRatio": {"type": "number", "description": "Fill slope ratio 1:n (default 1.75, range 1.0-4.0)"},
                    "cutRatio": {"type": "number", "description": "Cut slope ratio 1:n (default 1.75, range 1.0-4.0)"},
                    "includeDitch": {"type": "boolean", "description": "Add drainage ditches (default false)"},
                    "ditchDepth": {"type": "number", "description": "Ditch depth in meters (default 0.4)"},
                    "ditchWidth": {"type": "number", "description": "Ditch width in meters (default 0.5)"},
                },
                "required": ["terrainId", "leftEdgeId", "rightEdgeId"]
            }
        ),
        Tool(
            name="rc_longitudinal_profile",
            description="""Draw a 2D terrain longitudinal profile diagram for a road.
Finds the road's alignment curve via RouteDiscovery, samples terrain elevations at 2m stations,
draws baseline + terrain curve + elevation labels + km markers in profile space
(X=chainage, Y=(elevation-datum)*10). Requires 'road' name, not curveId.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "road": {"type": "string", "description": "Road name (e.g. Road_1)"},
                    "terrainId": {"type": "string", "description": "GUID of terrain (brep, surface, or mesh)"},
                    "origin": {
                        "type": "array", "items": {"type": "number"}, "minItems": 2, "maxItems": 3,
                        "description": "Point [x,y,z] where to draw the 2D diagram"
                    },
                    "labelSpacing": {"type": "number", "description": "Meters between elevation labels (default 20.0)"},
                },
                "required": ["road", "terrainId", "origin"]
            }
        ),
        Tool(
            name="rc_build_profile",
            description="""Build a canonical RoadProfileDefinition from features, semantic recipe, or observations.
Three input modes (detected by top-level keys):
- Mode A: explicit 'features' array (+ optional surfaces, elements)
- Mode B: semantic recipe with 'laneWidth' (+ optional curb, sidewalk, shoulder, median, guardrail)
- Mode C: annotated 'observations' from rc_extract_offsets (with agent-supplied role)
Returns canonical profile + validation + provenance. Input 'role' is accepted as alias for 'type'.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "name": {"type": "string", "description": "Profile name"},
                    "features": _object_array_schema("Mode A: explicit features with id, offset, role/type, styleRef"),
                    "observations": _object_array_schema("Mode C: annotated observations with curveId, side, offset, role"),
                    "laneWidth": {"type": "number", "description": "Mode B: lane width in meters"},
                    "lanesPerDirection": {"type": "integer", "description": "Mode B: lanes per direction (default 1)"},
                    "curb": {"type": "object", "description": "Mode B: { height, topWidth }"},
                    "sidewalk": {"type": "object", "description": "Mode B: { width }"},
                    "shoulder": {"type": "object", "description": "Mode B: { width }"},
                    "median": {"type": "object", "description": "Mode B: { width }"},
                    "guardrail": {"description": "Mode B: true or { postSpacing }"},
                    "surfaces": _object_array_schema("Optional surface definitions for 3D"),
                    "elements": _object_array_schema("Optional element definitions for 3D"),
                },
                "required": ["name"]
            }
        ),
        Tool(
            name="rc_validate_road_profile",
            description="""Validate a RoadProfileDefinition with three-tier readiness.
Returns structuralValid, footprintReady, realizationReady plus errors and warnings.
Unknown feature/surface/element types are structural errors.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "profile": {"type": "object", "description": "RoadProfileDefinition JSON"},
                },
                "required": ["profile"]
            }
        ),
        Tool(
            name="rc_store_road_profile",
            description="""Store a RoadProfileDefinition in the Rhino document under RC_RoadProfile::{name}.
Runs structural validation — rejects invalid profiles. Returns overwritten status.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "profile": {"type": "object", "description": "RoadProfileDefinition JSON"},
                },
                "required": ["profile"]
            }
        ),
        Tool(
            name="rc_project_offset_profile",
            description="""Project a RoadProfileDefinition to an OffsetProfile for 2D footprint consumers.
Drops surfaces and elements, preserves features as offset lines.
Accepts inline profile JSON or stored profile name.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "profile": {"type": "object", "description": "Inline RoadProfileDefinition JSON"},
                    "name": {"type": "string", "description": "Name of a stored road profile"},
                },
                "required": []
            }
        ),
        Tool(
            name="rc_road_footprint",
            description="""Generate 2D plan footprint curves from a centerline and an OffsetProfile.
Projects the centerline to XY (Z=0) and creates offset curves for each profile feature
with layer assignment, linetype, and print width from the active StyleSet.
This is a 2D plan linework tool — not a 3D surface generator.
Accepts stored profile/styleSet names or inline JSON.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "curveId": {"type": "string", "description": "GUID of the centerline curve"},
                    "profileName": {"type": "string", "description": "Name of a stored OffsetProfile (from rc_project_offset_profile + rc_validate_profile)"},
                    "profile": {"type": "object", "description": "Inline OffsetProfile JSON"},
                    "styleSetName": {"type": "string", "description": "Name of a stored StyleSet (optional, defaults to 'default_generic')"},
                    "styleSet": {"type": "object", "description": "Inline StyleSet JSON (optional)"},
                },
                "required": ["curveId"]
            }
        ),
        Tool(
            name="rc_resolve_edges",
            description="""Split road edge curves at intersection boundaries to produce midblock segments
with per-segment outward reference points for correct sidewalk/guardrail offset direction.

For each road's left and right edge curves, intersects with each intersection's realized
boundary curve, splits the edges, and classifies segments as midblock (outside all boundaries)
or discarded (inside an intersection).

Returns per road/side:
- midblockSegmentIds: ordered segment GUIDs
- midblockSegments: [{segmentId, midpoint, outwardReferencePoint, startPoint, endPoint, road, side}]
- discardedSegmentIds: hidden segments inside intersection boundaries
- intersectionZones: [{segmentId, intersectionId, road, side}]

Returns per intersection:
- corners: [{cornerId, curbReturnArcId, incomingRoad, incomingSide, outgoingRoad, outgoingSide, boundaryId, startPoint, endPoint, incomingBoundaryParameter, outgoingBoundaryParameter, offsetMode, outwardReferencePoint}]

The outwardReferencePoint is computed from the segment's midpoint and the closest point
on the route centerline, extended 5m outward. Use it directly as the referencePoint
parameter for rc_sidewalk and rc_guardrail calls. The corners array is the topology
handoff for rc_sidewalk_corners so corner sidewalks can use the authoritative join
contract from road_intersection_resolve rather than reconstructing corner ownership.

This is Phase 4b of the road network pipeline: after intersection resolution, before urban elements.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "roads": {
                        "type": "array",
                        "description": "Roads to process",
                        "items": {
                            "type": "object",
                            "properties": {
                                "roadName": {"type": "string", "description": "Road name (e.g. Road_1)"},
                                "routeCurveId": {"type": "string", "description": "GUID of route centerline curve (required for outward direction)"},
                                "leftEdgeCurveId": {"type": "string", "description": "GUID of left edge offset curve"},
                                "rightEdgeCurveId": {"type": "string", "description": "GUID of right edge offset curve"},
                            },
                            "required": ["roadName", "routeCurveId", "leftEdgeCurveId", "rightEdgeCurveId"]
                        }
                    },
                    "intersections": {
                        "type": "array",
                        "description": "Resolved intersections with boundary curves",
                        "items": {
                            "type": "object",
                            "properties": {
                                "intersectionId": {"type": "string", "description": "Identifier for this intersection"},
                                "boundaryId": {"type": "string", "description": "GUID of the realized boundary curve (closed)"},
                                "joinContract": {"type": "object", "description": "Optional authoritative joinContract from road_intersection_resolve; if omitted, rc_resolve_edges reads the persisted contract from the boundary object"},
                            },
                            "required": ["boundaryId"]
                        }
                    },
                },
                "required": ["roads", "intersections"]
            }
        ),
        Tool(
            name="rc_apply_intersection_ownership",
            description="""Reconcile carriageway ownership between road surfaces and resolved intersections.

For each provided road surface, splits it against the realized intersection boundary curves,
keeps only the outside fragments as road-owned approach surface, and hides the original
untrimmed road surface. The realized intersection surface remains the owner inside the
intersection boundary.

Returns per road/surface:
- hiddenOriginal: whether the original road surface was hidden
- createdIds: GUIDs of replacement road-approach surface fragments
- keptFragmentCount / discardedFragmentCount

Use this after road_intersection_resolve and before downstream surface-dependent steps
that should not see overlapping road/intersection carriageway ownership.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "roads": {
                        "type": "array",
                        "description": "Roads with one or more carriageway surface ids to reconcile",
                        "items": {
                            "type": "object",
                            "properties": {
                                "roadName": {"type": "string", "description": "Optional road name for metadata/reporting"},
                                "surfaceIds": {
                                    "type": "array",
                                    "items": {"type": "string"},
                                    "description": "GUIDs of road carriageway surfaces"
                                },
                                "surfaceId": {
                                    "type": "string",
                                    "description": "Single carriageway surface GUID (legacy convenience)"
                                },
                            }
                        }
                    },
                    "intersections": {
                        "type": "array",
                        "description": "Resolved intersections whose realized boundaries define the ownership cut",
                        "items": {
                            "type": "object",
                            "properties": {
                                "intersectionId": {"type": "string"},
                                "boundaryId": {"type": "string", "description": "GUID of the realized boundary curve"}
                            },
                            "required": ["boundaryId"]
                        }
                    }
                },
                "required": ["roads", "intersections"]
            }
        ),
        Tool(
            name="rc_apply_sidewalk_ownership",
            description="""Reconcile generated midblock sidewalk/curb surfaces against resolved intersections.

The active implementation is stable boundary-based ownership: each provided sidewalk surface is
split against the realized intersection boundary curves and only the outside fragments are kept.
The original superseded surface is hidden.

This is the sidewalk analogue of rc_apply_intersection_ownership. Use it after generating
midblock sidewalks and before combining them visually with rc_sidewalk_corners results.

Note: the richer arm-end seam-plane refinement is not the active route yet.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "surfaces": {
                        "type": "array",
                        "description": "Preferred explicit surface list. road/side fields are accepted for forward compatibility but are not required by the active boundary-based implementation.",
                        "items": {
                            "type": "object",
                            "properties": {
                                "surfaceId": {"type": "string", "description": "GUID of sidewalk surface from rc_sidewalk"},
                                "road": {"type": "string", "description": "Optional road name, reserved for future seam-plane refinement"},
                                "side": {"type": "string", "description": "Optional road side, reserved for future seam-plane refinement"}
                            },
                            "required": ["surfaceId"]
                        }
                    },
                    "surfaceIds": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Legacy convenience: plain GUID array of sidewalk surface ids"
                    },
                    "intersections": {
                        "type": "array",
                        "description": "Resolved intersections with realized boundary ids. joinContract may be included but is not required by the active boundary-based implementation.",
                        "items": {
                            "type": "object",
                            "properties": {
                                "intersectionId": {"type": "string"},
                                "boundaryId": {"type": "string", "description": "GUID of the realized boundary curve"},
                                "joinContract": {"type": "object", "description": "Optional joinContract from road_intersection_resolve"}
                            },
                            "required": ["boundaryId"]
                        }
                    }
                },
                "required": ["intersections"]
            }
        ),
        Tool(
            name="rc_sidewalk_corners",
            description="""Generate corner sidewalk surfaces around intersection curb return arcs.
Preferred input is the per-corner join contract returned by rc_resolve_edges:
[{cornerId, curbReturnArcId, incomingRoad, incomingSide, outgoingRoad, outgoingSide,
boundaryId, startPoint, endPoint, incomingBoundaryParameter, outgoingBoundaryParameter,
offsetMode, outwardReferencePoint}]. The endpoint extracts the true corner span from
the realized boundary when those boundary parameters are present, then applies
offsetMode directly. This avoids reconstructing a different major arc from three points.

For backward compatibility, curbReturnArcIds[] is still accepted, but that mode is less
topology-aware and may not guarantee exact joins.

Returns per corner: createdIds, curbSurfaceCount, sidewalkSurfaceCount.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "corners": {
                        "type": "array",
                        "description": "Preferred topology-aware corner contracts from rc_resolve_edges",
                        "items": {
                            "type": "object",
                            "properties": {
                                "cornerId": {"type": "string"},
                                "curbReturnArcId": {"type": "string"},
                                "incomingRoad": {"type": "string"},
                                "incomingSide": {"type": "string"},
                                "boundaryId": {"type": "string"},
                                "startPoint": {"type": "array", "items": {"type": "number"}},
                                "outgoingRoad": {"type": "string"},
                                "outgoingSide": {"type": "string"},
                                "endPoint": {"type": "array", "items": {"type": "number"}},
                                "incomingBoundaryParameter": {"type": "number"},
                                "outgoingBoundaryParameter": {"type": "number"},
                                "offsetMode": {"type": "string", "enum": ["increase_radius", "decrease_radius"]},
                                "outwardReferencePoint": {"type": "array", "items": {"type": "number"}},
                            },
                            "required": ["curbReturnArcId", "startPoint", "endPoint", "offsetMode"]
                        }
                    },
                    "curbReturnArcIds": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Legacy mode: GUIDs of curb return arc curves from road_intersection_resolve"
                    },
                    "sidewalkWidth": {"type": "number", "description": "Sidewalk width in meters (default 3.0)"},
                    "curbHeight": {"type": "number", "description": "Curb height in meters (default 0.2)"},
                    "curbTopWidth": {"type": "number", "description": "Curb top width in meters (default 0.3)"},
                }
            }
        ),
        Tool(
            name="rc_get_road_profile",
            description="""Retrieve a stored RoadProfileDefinition by name.
Returns the full profile JSON including features, surfaces, and elements.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "name": {"type": "string", "description": "Name of the stored road profile"},
                },
                "required": ["name"]
            }
        ),
    Tool(
        name="rc_list_road_profiles",
        description="""List all stored canonical road profile names in the current Rhino document.""",
        inputSchema={
            "type": "object",
            "properties": {},
            "required": []
        }
    ),
)


CONTAINED_RC_TOOLS: tuple[Tool, ...] = (*RC_TOOLS_PART1, *RC_TOOLS_PART2)
