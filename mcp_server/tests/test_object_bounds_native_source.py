"""Source-level guards for the boxes the object and measure tools report.

`CRhinoObject::BoundingBox()` covers the untrimmed surfaces behind a Brep, so a
60 x 120 x 100 mm bracket was reported as 72 x 144 x 120. The native plug-in
only runs inside Rhino, so these tests pin which box each handler reads and
check that the tool descriptions agree. They run without Rhino.

The behavioural counterparts are in ``test_object_bounds_live.py``.
"""

from __future__ import annotations

import re

import pytest

from .test_layer_object_tools_native_source import (
    DOCUMENT_HELPERS,
    GEOMETRY,
    NATIVE,
    SERIALIZER,
    _extract_function,
    _public_tools,
    _read,
)

BOUNDS = NATIVE / "Models" / "ObjectBounds.h"
MEASURE = NATIVE / "Handlers" / "MeasureHandler.cpp"
ARRAY = NATIVE / "Handlers" / "ArrayHandler.cpp"
BLOCKS = NATIVE / "Handlers" / "BlocksHandler.cpp"
CREATE = NATIVE / "Handlers" / "CreateHandler.cpp"
SELECTION = NATIVE / "Handlers" / "SelectionHandler.cpp"
DIRECTOR_FRAME = NATIVE / "Handlers" / "DirectorFrame.cpp"
DIRECTOR_PREPARE = NATIVE / "Handlers" / "DirectorPrepareHandler.cpp"
DIRECTOR_PLAY = NATIVE / "Handlers" / "DirectorWorkerPlayHandler.cpp"
SCENE_CAPTURE = NATIVE / "SceneGraph" / "SceneGeometryCapture.h"
SCENE_WATCHER = NATIVE / "SceneGraph" / "SceneGraphWatcher.cpp"
COMBINED = NATIVE / "Models" / "CombinedBounds.h"
SNAPSHOTS = NATIVE / "Models" / "Snapshots.h"
TEXTURE = NATIVE / "Handlers" / "TextureMappingHandler.cpp"
IMPORT = NATIVE / "Handlers" / "ImportExportHandler.cpp"
SESSION = NATIVE / "Handlers" / "SessionHandler.cpp"
RECORDER = NATIVE / "Interactive" / "SessionRecorder.cpp"
GUMBALL = NATIVE / "Interactive" / "GumballManager.cpp"
GUMBALL_CONTEXT = NATIVE / "Interactive" / "GumballContextBuilder.cpp"
GUMBALL_ROUTE = NATIVE / "Handlers" / "GumballContextHandler.cpp"
SCENE_GRAPH = NATIVE / "SceneGraph" / "SceneGraph.cpp"
SCENE_ROUTES = NATIVE / "Handlers" / "SceneGraphHandler.cpp"
SCENE_FEATURES = NATIVE / "SceneGraph" / "GeometryFeaturesService.h"

# An object's own BoundingBox(): obj->BoundingBox(), obj1->BoundingBox(), ...
_LOOSE_BOX = re.compile(r"\bobj\d?->BoundingBox\(")


def _flat(text: str) -> str:
    """Collapse whitespace, so a check can pin a whole statement."""
    return " ".join(text.split())


def test_one_helper_reads_object_bounds() -> None:
    source = _read(BOUNDS)
    body = _extract_function(source, "inline ObjectBounds ReadObjectBounds(")

    # A Brep is bounded by its geometry: without render meshes the object-level
    # box is that of the wireframe, which cuts into curved faces.
    brep = body.index("BoundsDetail::BrepBox(")
    object_level = body.index("obj->GetTightBoundingBox(")
    loose = body.index("obj->BoundingBox(")
    assert brep < object_level < loose

    # ON_Brep::GetTightBoundingBox alone misses bulges between the edges.
    brep_box = _extract_function(source, "inline bool BrepBox(")
    assert brep_box.index("GetTightBoundingBox(") < brep_box.index("GrowToFacePeaks(")

    for method in ("tight_geometry", "tight_object", "loose_fallback", "loose_block"):
        assert f'"{method}"' in body


def test_the_box_does_not_depend_on_render_meshes() -> None:
    # ON_Brep::GetTightBoundingBox also reads the faces' meshes. After a shaded
    # object was moved, a drilled sphere came out 0.046 too tall.
    brep_box = _extract_function(_read(BOUNDS), "inline bool BrepBox(")
    assert brep_box.index("DestroyMesh(ON::any_mesh)") < brep_box.index("GetTightBoundingBox(")
    assert "(meshed ? unmeshed : brep).GetTightBoundingBox(" in brep_box

    has_meshes = _flat(_extract_function(_read(BOUNDS), "inline bool HasFaceMeshes("))
    assert (
        "if (face.Mesh(ON::render_mesh) || face.Mesh(ON::analysis_mesh) "
        "|| face.Mesh(ON::preview_mesh)) return true; } return false; }"
    ) in has_meshes


def test_a_block_that_contains_itself_does_not_recurse_forever() -> None:
    grow = _flat(_extract_function(_read(BOUNDS), "inline BlockBox ReadBlockBox("))
    guard = grow.index("std::find(work.open.begin(), work.open.end(), def) != work.open.end()")
    entered = grow.index("work.open.push_back(def);")
    nested = grow.index("ReadBlockBox(nested->InstanceDefinition(),")
    left = grow.index("work.open.pop_back();")
    assert guard < entered < nested < left
    # The same block used twice side by side is legal, so nothing may return
    # between entering a definition and leaving it.
    assert "return " not in grow[entered:left]
    # An empty nested block leaves nothing out, so it must not count as inexact.
    read = _flat(_extract_function(_read(BOUNDS), "inline ObjectBounds ReadObjectBounds("))
    assert "bounds.empty = !bounds.box.IsValid() && bounds.incomplete.empty();" in read


@pytest.mark.parametrize(
    "path, signature, reader",
    [
        (MEASURE, "void HandleMeasureBbox(", "ReadObjectBounds(obj)"),
        (MEASURE, "void HandleMeasureDistance(", "ReadObjectBounds(obj1)"),
        (MEASURE, "void HandleMeasureDistance(", "ReadObjectBounds(obj2)"),
        (MEASURE, "void HandleMeasureCentroid(", "ReadObjectBounds(obj)"),
        (GEOMETRY, "void HandleGeometry(", "CaptureObjectBounds(obj, snap.bbox)"),
        (
            DOCUMENT_HELPERS,
            "inline ObjectSnapshot CaptureObjectSnapshot(",
            "CaptureObjectBounds(obj, snap.bbox, BlockBounds::Loose)",
        ),
        (
            CREATE,
            "static ObjectSnapshot CaptureCreatedObject(",
            "CaptureObjectBounds(obj, snap.bbox)",
        ),
        (ARRAY, "ON_3dPoint GetPolarReferencePoint(", "centers.Add(*src)"),
        (
            BLOCKS,
            "static CombinedBounds ReadDefinitionBounds(",
            "bounds.Add(*obj)",
        ),
        (BLOCKS, "void HandleBlockObjectsDetailed(", "combined.Add(*obj)"),
        (BLOCKS, "void HandleBlockCompare(", "combined.Add(*obj)"),
        (COMBINED, "ObjectBounds Add(", "ReadObjectBounds(&obj, BlockBounds::Tight, &m_work, m_frame)"),
        (DIRECTOR_PREPARE, "void HandleDirectorPrepareTake(", "ReadObjectBounds(defObj)"),
        (DIRECTOR_PLAY, "bool TryGetTightBbox(", "ReadObjectBounds(obj)"),
        (
            DIRECTOR_FRAME,
            "DirectorPoseBboxResult DirectorObjectPoseBbox(",
            "ReadObjectBounds(&obj)",
        ),
    ],
)
def test_handlers_do_not_read_the_loose_box(path, signature, reader) -> None:
    body = _extract_function(_read(path), signature)
    assert reader in body
    assert not _LOOSE_BOX.search(body)
    assert "GetTightBoundingBox(" not in body


def test_only_stated_exceptions_read_the_sdk_object_box() -> None:
    """CRhinoObject::GetTightBoundingBox bounds the wireframe of an unshaded
    Brep: a drilled sphere of radius 10 came out as x -3..10. New callers must
    use ReadObjectBounds or be listed here with a reason."""
    allowed = {
        # The shared reader itself: the Brep's own box, then the SDK's for the
        # types where it is right, as a block member and as an object.
        "ObjectBounds.h": ["brep)", "member", "obj"],
        # Diagnostic: records what the SDK reports, next to the pose box.
        "DirectorFrame.cpp": ["obj"],
        # Block instances in scene capture; the comment there gives the cost.
        "SceneGeometryCapture.h": ["obj"],
        # The mesh of a SubD's limit surface, made for this measurement.
        "ImportExportHandler.cpp": ["limitMesh"],
    }
    found: dict[str, list[str]] = {}
    for path in NATIVE.rglob("*"):
        if path.suffix not in (".cpp", ".h") or "vendor" in path.parts:
            continue
        # Any receiver counts, whatever the variable is called.
        hits = re.findall(r"(\w*(?:\(\)|\))?)\s*(?:->|\.)GetTightBoundingBox\(", _read(path))
        if hits:
            found[path.name] = sorted(hits)
    assert found == allowed


def test_only_stated_exceptions_read_the_loose_object_box() -> None:
    """BoundingBox() of an object or of its geometry covers the untrimmed
    surfaces behind a Brep. New callers must use ReadObjectBounds or be listed
    here with a reason."""
    allowed = {
        # The shared reader's own fallback.
        "ObjectBounds.h": 2,
        # Settles what is wholly inside or outside a volume before measuring.
        "SelectionHandler.cpp": 1,
        "BlocksHandler.cpp": 1,
        # Fallback for objects over the size limits; reported as loose.
        "SceneGeometryCapture.h": 1,
        # Runs for every changed object of every command; reported as loose.
        "SessionRecorder.cpp": 1,
        # Diagnostic: records what the SDK reports, next to the pose box.
        "DirectorFrame.cpp": 1,
    }
    receiver = re.compile(
        r"\b(?:obj\d?|pObj|inst|member|defObj|geom|g|Geometry\(\))(?:->|\.)BoundingBox\(\)"
    )
    found: dict[str, int] = {}
    for path in NATIVE.rglob("*"):
        if path.suffix not in (".cpp", ".h") or "vendor" in path.parts:
            continue
        code = re.sub(r"//[^\n]*", "", _read(path))
        if hits := receiver.findall(code):
            found[path.name] = len(hits)
    assert found == allowed


def test_the_reader_can_measure_along_other_axes() -> None:
    body = _flat(_extract_function(_read(BOUNDS), "inline ObjectBounds ReadObjectBounds("))
    assert "frame ? *frame * inst->InstanceXform() : inst->InstanceXform()" in body
    assert "BoundsDetail::BrepBox(*brep, frame, bounds.box, bounds.sampled)" in body
    assert "obj->GetTightBoundingBox(bounds.box, false, frame)" in body
    # The loose box is in world coordinates until it is turned as well.
    loose = body.index("bounds.box = obj->BoundingBox();")
    assert loose < body.index("bounds.box.Transform(*frame);")


def test_find_instances_judges_by_the_visible_geometry() -> None:
    body = _flat(_extract_function(_read(BLOCKS), "void HandleBlockFindInstances("))
    assert (
        "if (!instBox.IsValid() || !bboxFilter.Includes(instBox)) "
        "instBox = judged.Add(*inst, EmptyBlocks::List).box;"
    ) in body
    assert "judged.WriteTo(wr.data);" in body


def test_gumball_reports_and_aligns_to_the_visible_geometry() -> None:
    assert "CaptureObjectBounds(pObj, sum.bbox, BlockBounds::Tight, &work);" in _read(GUMBALL_CONTEXT)
    route = _read(GUMBALL_ROUTE)
    # Two zero vectors would be a box at the origin.
    assert 'o["bboxMin"] = obj.bbox.valid ? nlohmann::json(obj.bbox.min) : nlohmann::json(nullptr);' in route
    assert 'o["bboxMax"] = obj.bbox.valid ? nlohmann::json(obj.bbox.max) : nlohmann::json(nullptr);' in route
    assert "WriteBBoxQuality(o, obj.bbox);" in route
    assert "whole.Add(*pObj);" in _read(GUMBALL)


def test_the_session_recorder_labels_its_cheap_box() -> None:
    capture = _flat(_extract_function(_read(RECORDER), "LineageObjectSummary CLineageObserver::CaptureSummary("))
    assert 's.bboxMethod = CRhinoInstanceObject::Cast(&obj) ? "loose_block" : "loose_fallback";' in capture
    summary = _extract_function(_read(SESSION), "nlohmann::json SerializeLineageObjectSummary(")
    assert 'j["bboxMethod"] = obj.bboxMethod;' in summary


@pytest.mark.parametrize(
    "signature",
    [
        "void HandleUvBox(",
        "void HandleUvPlanar(",
        "void HandleUvCylinder(",
        "void HandleUvSphere(",
    ],
)
def test_texture_mapping_centres_on_the_visible_geometry(signature) -> None:
    body = _extract_function(_read(TEXTURE), signature)
    assert "WriteBoundsQuality(" in body
    # An object without a box is reported, and the others are still mapped.
    assert "catch (const std::exception& ex)" in body[: body.index("mappedCount++")]


def test_import_placement_refuses_a_box_with_something_left_out() -> None:
    body = _flat(_extract_function(_read(IMPORT), "static bool ComputeLimitSurfacePlaneBox("))
    assert "if (!obj || obj->IsDeleted() || !obj->Geometry())" in body
    assert "is missing" in body
    assert "bounds.Add(*obj)" in body
    assert "if (!read.incomplete.empty() || (!read.box.IsValid() && !read.empty))" in body
    # A loose member is no reason to refuse, but it has to be said.
    # After scaling, grounding goes by a second measurement.
    source = _flat(_read(IMPORT))
    assert "placement.WriteTo(transformRecord);" in source
    assert "ComputeLimitSurfacePlaneBox(pDoc, geomIds, scaled, w2p, pbox, bboxErr)" in source
    assert "scaled.WriteTo(transformRecord);" in source


def test_scene_nodes_say_how_they_were_measured() -> None:
    capture = _flat(_extract_function(_read(SCENE_CAPTURE), "inline void CaptureObjectSceneFeatures("))
    for method in ("sdk_block", "loose_block", "loose_fallback", "incomplete"):
        assert f'"{method}"' in capture, method
    oriented = _flat(_extract_function(_read(SCENE_CAPTURE), "inline void ExtractObbMetrics("))
    assert "ReadObjectBounds(&obj, BlockBounds::Tight, nullptr, &worldToLocal)" in oriented
    assert '"sample_points"' in oriented
    assert '"world_box"' in _extract_function(
        _read(SCENE_CAPTURE), "inline void FallbackObbFromWorldBBox("
    )

    graph = _read(SCENE_GRAPH)
    assert "node.bboxQuality = ev.bboxQuality;" in _extract_function(
        graph, "SceneNode CSceneGraph::BuildNodeFromEvent("
    )
    assert "ev.bboxQuality != existing.bboxQuality" in graph
    full = _extract_function(_read(SCENE_ROUTES), "json SerializeNodeFull(")
    assert 'WriteQuality(j, "bboxMethod", "bboxSampled", "bboxIssue", n.bboxQuality);' in full
    assert 'WriteQuality(j["obb"], "method", "sampled", "issue", n.obb.quality);' in full


def test_the_scene_summary_says_when_its_sizes_are_approximate() -> None:
    summary = _flat(_extract_function(_read(SCENE_GRAPH), "std::string CSceneGraph::GetNodeSummary("))
    assert summary.index('method == "incomplete"') < summary.index('" from an approximate box ("')


def test_scene_blocks_with_missing_members_are_marked() -> None:
    source = _read(SCENE_CAPTURE)
    points = _flat(_extract_function(source, "inline void GatherInstanceDefinitionPointsRecursive("))
    assert "if (!defObj || !defObj->Geometry()) { outTruncated = true;" in points
    topology = _flat(_extract_function(source, "inline void GatherInstanceTopologyRecursive("))
    assert "if (!defObj || !defObj->Geometry()) { outMissing = true;" in topology


def test_the_scene_graph_names_objects_it_could_not_measure() -> None:
    graph = _read(SCENE_GRAPH)
    assert "data.unmeasuredIds.insert(ev.id);" in graph
    assert "m_unmeasuredIds.insert(ev.id);" in graph
    assert "snap->unmeasuredIds = m_unmeasuredIds;" in graph
    assert _read(SCENE_ROUTES).count("WriteUnmeasured(") >= 5


def test_fill_ratios_say_which_boxes_they_used() -> None:
    assert "item.obbMethod = " in _read(SCENE_FEATURES)
    assert "item.aabbMethod = " in _read(SCENE_FEATURES)
    for key in ("obbMethod", "aabbMethod"):
        assert f'{{"{key}", item.{key}}}' in _read(SCENE_ROUTES)


def test_director_manifest_and_prepare_report_the_readers_method() -> None:
    # Python compares the two boxes at 4 decimals, so both must come from the
    # same reader, and neither may put its own label on the box.
    detailed = _extract_function(_read(BLOCKS), "void HandleBlockObjectsDetailed(")
    prepare = _extract_function(_read(DIRECTOR_PREPARE), "void HandleDirectorPrepareTake(")
    assert "WriteBoundsQuality(info, bounds);" in detailed
    assert 'member["bboxMethod"] = bounds.method;' in prepare


def test_worker_play_refuses_a_loose_box() -> None:
    body = _extract_function(_read(DIRECTOR_PLAY), "bool TryGetTightBbox(")
    assert "return bounds.tight;" in body
    assert "bool tight = false;" in _read(BOUNDS)

    reader = _extract_function(_read(BOUNDS), "inline ObjectBounds ReadObjectBounds(")
    # A block is tight only when every part was read and none had a loose box.
    assert "bounds.tight = bounds.box.IsValid() && bounds.incomplete.empty() && !block.loose;" in reader
    assert reader.count("bounds.tight = true;") == 2
    assert reader.rindex("bounds.tight = true;") < reader.index("obj->BoundingBox(")


def test_select_volume_measures_only_what_the_loose_box_leaves_open() -> None:
    # Whole statements in a row: an inverted condition would skip the objects
    # inside the volume or measure the ones already settled.
    assert (
        "ON_BoundingBox objBox = obj->BoundingBox(); "
        "if (objBox.IsValid() && selBox.IsDisjoint(objBox)) continue; "
        "if (!objBox.IsValid() || !selBox.Includes(objBox)) "
        "objBox = judged.Add(*obj, EmptyBlocks::List).box;"
    ) in _flat(_extract_function(_read(SELECTION), "void HandleSelect("))


def test_scene_capture_reads_new_breps_through_the_shared_reader() -> None:
    body = _extract_function(_read(SCENE_CAPTURE), "inline void CaptureObjectSceneFeatures(")
    instance = body.index("if (allowTight && isInstance)")
    sdk = body.index("obj.GetTightBoundingBox(bounds.box)")
    shared = body.index("ReadObjectBounds(&obj)")
    assert instance < sdk < shared

    # The size limit in front of it lets ordinary Breps through.
    limit = _flat(_extract_function(_read(SCENE_CAPTURE), "inline bool CanUseTightBboxFast("))
    assert "return brep->m_F.Count() <= kMaxTopoFaces;" in limit
    assert "static constexpr int kMaxTopoFaces = 512;" in _read(SCENE_CAPTURE)


def test_the_scene_watcher_measures_a_moved_object_once() -> None:
    # Rhino sends replace, delete and add for one move. Capturing at replace as
    # well as at add measured every moved object twice.
    source = _read(SCENE_WATCHER)
    header = _read(SCENE_WATCHER.with_suffix(".h"))
    assert "::OnReplaceObject(" not in source
    assert not re.search(r"void\s+OnReplaceObject\(", header)
    for signature in ("::OnAddObject(", "::OnUnDeleteObject("):
        body = _extract_function(source, "void CSceneGraphWatcher" + signature)
        assert body.count("CaptureEvent(") == 1, signature


def test_routes_name_the_objects_whose_box_is_not_exact() -> None:
    add = _flat(_extract_function(_read(COMBINED), "ObjectBounds Add("))
    # An empty block leaves nothing out of a union, but a caller that tests
    # objects one by one has to hear that this one could not be tested.
    assert (
        "if (!bounds.tight && (!bounds.empty || empty == EmptyBlocks::List))"
    ) in add
    write = _extract_function(_read(COMBINED), "void WriteTo(")
    for key in ("bboxInexactCount", "bboxInexactObjects", "bboxSampled"):
        assert f'data["{key}"]' in write

    for path, signature, target in (
        (BLOCKS, "void HandleBlockObjectsDetailed(", "combined.WriteTo(wr.data);"),
        (BLOCKS, "void HandleBlockCompare(", "combined.WriteTo(defJson);"),
        (BLOCKS, "void HandleBlockRebase(", "before.WriteTo(wr.data);"),
        (BLOCKS, "void HandleBlockRebaseRecursive(", "leafBounds.WriteTo("),
        (SELECTION, "void HandleSelect(", "judged.WriteTo(data);"),
        (ARRAY, "void HandlePolar(", "centers.WriteTo(wr.data);"),
    ):
        assert target in _extract_function(_read(path), signature), signature


@pytest.mark.parametrize(
    "signature, bounds",
    [
        ("void HandleBlockRebase(", "before"),
        ("void HandleBlockRebaseRecursive(", "leafBounds"),
    ],
)
def test_rebase_refuses_an_anchor_from_an_inexact_box(signature, bounds) -> None:
    body = _flat(_extract_function(_read(BLOCKS), signature))
    refused = body.index(f"if ({bounds}.Inexact()) throw std::invalid_argument(")
    assert body.index(f"const CombinedBounds {bounds} = ReadDefinitionBounds(") < refused
    assert refused < body.index("GetRebaseAnchorPoint(")
    assert refused < body.index("ExecuteRebase(")
    assert f"{bounds}.Describe()" in body
    # A sampled box is a good anchor: ordinary curved parts must keep working.
    inexact = _flat(_extract_function(_read(COMBINED), "bool Inexact("))
    assert "return m_count > 0;" in inexact


@pytest.mark.parametrize(
    "signature, collector",
    [
        ("static CombinedBounds ReadDefinitionBounds(", "bounds.AddMissing(i, obj);"),
        ("void HandleBlockObjectsDetailed(", "combined.AddMissing(i, obj);"),
        ("void HandleBlockCompare(", "combined.AddMissing(i, obj);"),
    ],
)
def test_block_boxes_name_the_members_that_could_not_be_read(signature, collector) -> None:
    body = _flat(_extract_function(_read(BLOCKS), signature))
    # Skipping such a member without a word makes the box look complete.
    skipped = body.index("if (!obj || !obj->Geometry())")
    assert skipped < body.index(collector) < body.index("continue;", skipped)
    assert body.index(collector) < body.index(".Add(*obj)")

    missing = _flat(_extract_function(_read(COMBINED), "void AddMissing("))
    assert "List({" in missing
    assert "++m_count;" in _extract_function(_read(COMBINED), "void List(")
    assert '{"bboxMethod", "missing"}' in missing
    assert '{"index", index}' in missing


def test_an_object_without_a_box_does_not_get_one_at_the_origin() -> None:
    capture = _flat(_extract_function(_read(DOCUMENT_HELPERS), "inline void CaptureObjectBounds("))
    assert "bbox.valid = bounds.box.IsValid(); if (bbox.valid) {" in capture
    box = _flat(_extract_function(_read(SERIALIZER), "nlohmann::json SerializeBBox("))
    assert box.index("if (!b.valid) return nullptr;") < box.index('"min"')


def test_distance_refuses_an_object_without_a_box() -> None:
    body = _flat(_extract_function(_read(MEASURE), "void HandleMeasureDistance("))
    for box, uuid in (("from", "fromUuid"), ("to", "toUuid")):
        refused = body.index(f"if (!{box}.box.IsValid()) throw std::runtime_error(")
        assert f"UuidToString({uuid})" in body[refused : body.index(";", refused)]
        assert refused < body.index("GetClosestPoint(")


def test_distance_uses_the_closest_pair_of_the_two_boxes() -> None:
    # Each box's point nearest the other's centre is not a closest pair: boxes
    # over x 0..100 and 1..3 overlap, but came out 1 apart.
    body = _flat(_extract_function(_read(MEASURE), "void HandleMeasureDistance("))
    assert "from.box.GetClosestPoint(to.box, cp1, cp2)" in body
    assert "ClosestPoint(bb" not in body
    for key, bounds in (("fromBox", "from"), ("toBox", "to")):
        assert f'WriteBoundsQuality(data["{key}"], {bounds});' in body


def test_centroid_says_how_it_was_found() -> None:
    body = _flat(_extract_function(_read(MEASURE), "void HandleMeasureCentroid("))
    assert 'data["centroidMethod"] = method;' in body
    for method in (
        "area_centroid",
        "projected_area_centroid",
        "curve_midpoint",
        "point",
        "bbox_center",
    ):
        assert f'method = "{method}";' in body, method
    # A box centre carries what is known about the box.
    fallback = body.index('method = "bbox_center";')
    assert body.index("ReadObjectBounds(obj)") < fallback < body.index("WriteBoundsQuality(data, bounds)")


def test_a_box_travels_with_what_is_known_about_it() -> None:
    quality = _flat(_extract_function(_read(COMBINED), "inline void WriteBoundsQuality("))
    assert 'data["bboxMethod"] = bounds.method;' in quality
    assert 'if (bounds.sampled) data["bboxSampled"] = true;' in quality
    assert 'if (!bounds.incomplete.empty()) data["bboxIssue"] = bounds.incomplete;' in quality

    snapshot = _flat(_read(SNAPSHOTS))
    box = snapshot[snapshot.index("struct BBoxSnapshot {") :]
    box = box[: box.index("// --- Base object")]
    for member in ("std::string method;", "bool sampled = false;", "std::string issue;"):
        assert member in box
    # One place serializes it, for listings, geometry and created objects alike.
    write = _flat(
        _extract_function(_read(SERIALIZER), "void WriteBBox(")
        + _extract_function(_read(SERIALIZER), "void WriteBBoxQuality(")
    )
    for key in ("bbox", "bboxMethod", "bboxSampled", "bboxIssue"):
        assert f'j["{key}"]' in write
    for signature in (
        "nlohmann::json SerializeObject(const ObjectSnapshot& obj)",
        "nlohmann::json SerializeGeometryDetailed(const GeometrySnapshot& snap)",
    ):
        assert "WriteBBox(j, " in _extract_function(_read(SERIALIZER), signature)


def test_a_curved_face_settled_only_by_samples_is_reported_as_sampled() -> None:
    peaks = _flat(_extract_function(_read(BOUNDS), "inline FaceBox GrowToFacePeaks("))
    # Exact only when the control hull ends up inside the box: before sampling,
    # or after the box grew to the peaks that were found.
    assert peaks.count("return FaceBox::Exact;") == 1
    assert peaks.rstrip("} ").endswith("return settled() ? FaceBox::Exact : FaceBox::Sampled;")
    # A surface that cannot be evaluated must not pass as measured.
    assert "PointAt(" not in _extract_function(_read(BOUNDS), "inline bool FacePoint(")
    assert "if (!FacePoint(" in peaks and "return FaceBox::Failed;" in peaks
    # RhinoIsPointOnFace wants a tolerance in the face's own space.
    assert "RhinoIsPointOnFace(face, faceTol, false, u, v)" in peaks


def test_an_incomplete_block_is_not_an_ordinary_loose_box() -> None:
    grow = _flat(_extract_function(_read(BOUNDS), "inline BlockBox ReadBlockBox("))
    for reason in (
        "has no definition",
        "contains itself",
        "holds no object",
        "has no bounding box",
        "levels deep",
        "too large",
    ):
        assert reason in grow, reason
    read = _flat(_extract_function(_read(BOUNDS), "inline ObjectBounds ReadObjectBounds("))
    assert '!bounds.incomplete.empty() ? "incomplete"' in read
    # The array would orbit a guessed centre.
    point = _flat(_extract_function(_read(ARRAY), "ON_3dPoint GetPolarReferencePoint("))
    assert point.index("if (!bounds.incomplete.empty()) throw StructuredError(") < point.index(
        "bounds.box.Center()"
    )
    assert '"bbox_incomplete"' in point


def test_measuring_a_block_has_limits_and_reuses_repeated_definitions() -> None:
    source = _flat(_read(BOUNDS))
    assert "kMaxDepth" in source and "kMaxMembers" in source
    grow = _flat(_extract_function(_read(BOUNDS), "inline BlockBox ReadBlockBox("))
    # The box of a definition depends on the rotation and scale of its use, not
    # on where it sits, so each such pair is measured once per request.
    assert grow.index("work.known.find(key)") < grow.index("work.open.push_back(def);")
    # A result that a limit cut short is only used again where the limit would
    # cut at least as much. Starting higher up, or with more of the budget
    # left, the same block is measured afresh.
    assert "work.known.insert_or_assign(key," in grow
    reuse = grow[grow.index("work.known.find(key)") : grow.index("work.open.push_back(def);")]
    assert "!found->second.cutShort || (depth >= found->second.depth && spent >= found->second.spent)" in reuse
    # Set at both limits and passed up, but not for a cycle or a missing member.
    assert grow.count("cutShort = true;") == 2
    assert "result.cutShort = result.cutShort || inner.cutShort;" in grow
    # The limit is per object. Shared by a request, it would cut off the last
    # blocks of a large but ordinary file.
    top = _flat(_extract_function(_read(BOUNDS), "inline ObjectBounds ReadObjectBounds("))
    assert top.index("shared.members = 0;") < top.index("BoundsDetail::ReadBlockBox(")
    # Never the SDK's own recursion over a structure this reader gave up on.
    read = _flat(_extract_function(_read(BOUNDS), "inline ObjectBounds ReadObjectBounds("))
    tight_block = read[read.index("blocks == BlockBounds::Tight") : read.index("ON_Brep::Cast(")]
    assert "BoundingBox()" not in tight_block and "return bounds;" in tight_block


def test_select_reports_an_object_rhino_did_not_select() -> None:
    body = _flat(_extract_function(_read(SELECTION), "void HandleSelect("))
    # CRhinoObject::Select returns 0 when it refuses. Every predicate goes
    # through the one helper that looks.
    assert body.count("->Select(true)") == 1
    helper = body[body.index("auto selectObject =") :]
    assert helper.index("->Select(true) == 0") < helper.index("refused.insert(") < helper.index("};")
    assert 'data["notSelectedIds"]' in body


def test_rebase_never_writes_an_invalid_box_as_numbers() -> None:
    body = _flat(_extract_function(_read(BLOCKS), "static nlohmann::json BoundingBoxToJsonRounded("))
    assert body.index("if (!bbox.IsValid()) return nullptr;") < body.index("bbox.Min()")
    detailed = _flat(_extract_function(_read(BLOCKS), "void HandleBlockObjectsDetailed("))
    assert 'info["bbox"] = nullptr;' in detailed
    # Null slots are named by index with the other unreadable members.
    plain = _extract_function(_read(BLOCKS), "void HandleBlockRebase(")
    assert "CountNullDefinitionObjects(" not in plain


@pytest.mark.parametrize(
    "signature", ["void HandleBlockRebase(", "void HandleBlockRebaseRecursive("]
)
def test_rebase_names_the_objects_before_it_says_there_is_no_box(signature) -> None:
    body = _flat(_extract_function(_read(BLOCKS), signature))
    # With every box unavailable both checks fail; only the first names anything.
    assert body.index(".Inexact())") < body.index("has no valid geometry bounding box")
    # The box read back afterwards carries the same report.
    after = body.index("after = ExecuteRebase(")
    assert after < body.index("after.WriteTo(wr.data);")


def test_rebase_dry_run_refuses_what_execute_would_refuse() -> None:
    body = _flat(_extract_function(_read(BLOCKS), "void HandleBlockRebase("))
    assert body.index("CheckDefinitionMaterializability(pDef)") < body.index("if (dryRun) return wr;")
    source = _read(BLOCKS)
    # The first match is only the forward declaration.
    definition = source.rindex("static std::string GeometryTypeName(")
    names = _extract_function(source[definition:], "static std::string GeometryTypeName(")
    assert 'if (ON_InstanceRef::Cast(geom)) return "nested block";' in _flat(names)


def test_polar_array_refuses_a_source_without_a_box_only_when_it_needs_one() -> None:
    source = _read(ARRAY)
    point = _flat(_extract_function(source, "ON_3dPoint GetPolarReferencePoint("))
    assert point.index("if (!bounds.box.IsValid()) throw StructuredError(") < point.index(
        "bounds.box.Center()"
    )
    assert '"bbox_unavailable"' in point

    polar = _flat(_extract_function(source, "void HandlePolar("))
    assert (
        "if (!params.rotate) { for (size_t s = 0; s < sources.size(); ++s) "
        "referencePoints[s] = GetPolarReferencePoint(sources[s], centers); }"
    ) in polar
    assert polar.index("GetPolarReferencePoint(") < polar.index("TransformCopyOrThrow(")


def test_worker_play_says_when_the_track_was_measured_differently() -> None:
    source = _read(DIRECTOR_PLAY)
    assert 'sourceBboxMethod = sourceState["bbox_method"].get<std::string>();' in source
    flat = _flat(source)
    assert (
        "if (objectTrack.sourceBboxMethod != observedMethod) { measuredDifferently = true;"
    ) in flat
    # Both the start-of-track check and the mid-track one report it.
    assert flat.count("objectTrack, observedMethod);") == 2
    hint = flat[flat.index('evidence["hint"] ='):]
    assert "Compile the take again" in hint[: hint.index(";")]
    assert flat.index("if (measuredDifferently)") < flat.index('evidence["hint"] =')


def test_responses_say_which_box_they_carry() -> None:
    measure = _read(MEASURE)
    assert "WriteBoundsQuality(data, bounds);" in _extract_function(measure, "void HandleMeasureBbox(")
    assert 'data["method"] = "bounding_box_approximation"' in _extract_function(
        measure, "void HandleMeasureDistance("
    )


@pytest.mark.asyncio
async def test_tool_descriptions_state_what_the_box_is(monkeypatch) -> None:
    tools = await _public_tools(monkeypatch)

    for name in (
        "rhino_measure_bbox",
        "rhino_objects",
        "rhino_selection",
        "rhino_geometry",
        "rhino_create",
        "rhino_block_objects_detailed",
    ):
        assert "bboxMethod" in tools[name].description, name

    bbox = tools["rhino_measure_bbox"].description
    assert "loose_fallback" in bbox
    assert "loose_block" in tools["rhino_objects"].description
    assert "loose_block" in tools["rhino_selection"].description

    select = tools["rhino_select"].description
    assert "visible geometry" in select
    assert "its center" in select
    assert "is not selected" in select
    # The predicates are a union. The description used to say they intersect.
    assert "matches any of them" in select
    assert "intersect" not in select
    assert "counts twice" in select

    for name in ("rhino_select", "rhino_block_compare", "rhino_block_objects_detailed"):
        assert "bboxInexactCount" in tools[name].description, name
    polar = tools["rhino_array_polar"].description
    assert "bbox_unavailable" in polar and "bboxInexactObjects" in polar
    for name in ("rhino_block_rebase", "rhino_block_rebase_recursive"):
        assert "no exact bounding box" in tools[name].description, name
    # The plain rebase refuses every nested block, empty or not.
    plain = tools["rhino_block_rebase"].description
    assert "ignored" not in plain
    assert "nested blocks" in plain and "dry run included" in plain

    # Rhino counts a block's members on turned-off layers, though it does not
    # draw them, so "visible geometry" alone would be wrong.
    for name in (
        "rhino_measure_bbox",
        "rhino_select",
        "rhino_block_objects_detailed",
        "rhino_block_compare",
    ):
        assert "turned-off layer" in tools[name].description, name

    for name in ("rhino_block_objects_detailed", "rhino_block_compare"):
        assert "missing" in tools[name].description, name
    for name in ("rhino_geometry", "rhino_objects"):
        assert "bbox is null" in tools[name].description.replace("`", ""), name
    assert "refused" in tools["rhino_measure_distance"].description

    distance = tools["rhino_measure_distance"].description
    assert "bounding box" in distance.lower()
    assert "overlap" in distance and "fromBox" in distance
    # rhino_closest_point works on the untrimmed surface, so it is not "the
    # geometry itself", and it does not take block instances.
    assert "to the geometry itself" not in distance
    closest = tools["rhino_closest_point"].description
    assert "trim" in closest and "block instances" in closest

    centroid = tools["rhino_measure_centroid"].description
    for method in ("area_centroid", "projected_area_centroid", "curve_midpoint", "bbox_center"):
        assert method in centroid, method

    assert "bboxSampled" in bbox and "incomplete" in bbox and "bboxIssue" in bbox
    for name in ("rhino_objects", "rhino_geometry", "rhino_create", "rhino_block_objects_detailed"):
        assert "rhino_measure_bbox" in tools[name].description, name
    for name in ("rhino_block_rebase", "rhino_block_rebase_recursive"):
        assert "bboxSampled" in tools[name].description, name
    assert "notSelectedIds" in select
    find = tools["rhino_block_find_instances"].description
    assert "visible geometry" in find and "bboxInexactObjects" in find
    scene = tools["scene_graph"].description
    for word in ("bboxMethod", "sdk_block", "sample_points", "unmeasuredIds"):
        assert word in scene, word
    assert "it can be too small or too large" in scene
    for shape in ("box", "planar", "cylinder", "sphere"):
        assert "bboxMethod" in tools[f"rhino_apply_uv_{shape}_mapping"].description, shape
    assert "bbox_incomplete" in polar
