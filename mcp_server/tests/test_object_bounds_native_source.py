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
INEXACT = NATIVE / "Models" / "InexactBounds.h"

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
    grow = _flat(_extract_function(_read(BOUNDS), "inline bool GrowToBlockMembers("))
    guard = grow.index(
        "if (!def || std::find(open.begin(), open.end(), def) != open.end()) return false;"
    )
    entered = grow.index("open.push_back(def);")
    nested = grow.index("GrowToBlockMembers(*nested, xform, box, open) && tight")
    left = grow.index("open.pop_back(); return tight;")
    assert guard < entered < nested < left
    # The same block used twice side by side is legal, so nothing may return
    # between entering a definition and leaving it.
    assert "return" not in grow[entered:left]
    # An empty nested block leaves nothing out, so it must not count as inexact.
    read = _flat(_extract_function(_read(BOUNDS), "inline ObjectBounds ReadObjectBounds("))
    assert "if (!bounds.box.IsValid()) { bounds.empty = true; return bounds; } bounds.tight = true;" in read
    # A missing member makes the box incomplete.
    assert "if (!member) { tight = false; continue; }" in grow


@pytest.mark.parametrize(
    "path, signature, reader",
    [
        (MEASURE, "void HandleMeasureBbox(", "ReadObjectBounds(obj)"),
        (MEASURE, "void HandleMeasureDistance(", "ReadObjectBounds(obj1)"),
        (MEASURE, "void HandleMeasureCentroid(", "ReadObjectBounds(obj)"),
        (GEOMETRY, "void HandleGeometry(", "CaptureObjectBounds(obj, snap.bbox, snap.bboxMethod)"),
        (
            DOCUMENT_HELPERS,
            "inline ObjectSnapshot CaptureObjectSnapshot(",
            "CaptureObjectBounds(obj, snap.bbox, snap.bboxMethod, BlockBounds::Loose)",
        ),
        (
            CREATE,
            "static ObjectSnapshot CaptureCreatedObject(",
            "CaptureObjectBounds(obj, snap.bbox, snap.bboxMethod)",
        ),
        (ARRAY, "ON_3dPoint GetPolarReferencePoint(", "ReadObjectBounds(src)"),
        (
            BLOCKS,
            "static ON_BoundingBox GetBlockDefinitionBoundingBox(",
            "ReadObjectBounds(obj)",
        ),
        (BLOCKS, "void HandleBlockObjectsDetailed(", "ReadObjectBounds(obj)"),
        (BLOCKS, "void HandleBlockCompare(", "ReadObjectBounds(obj)"),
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
        # The other call reads the oriented box of the geometry.
        "SceneGeometryCapture.h": ["Geometry()", "obj"],
        # Bare geometry measured in another frame, not a reported object box.
        "ImportExportHandler.cpp": ["geom", "limitMesh", "mesh"],
        "TextureMappingHandler.cpp": ["geom"],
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


def test_director_manifest_and_prepare_report_the_readers_method() -> None:
    # Python compares the two boxes at 4 decimals, so both must come from the
    # same reader, and neither may put its own label on the box.
    detailed = _extract_function(_read(BLOCKS), "void HandleBlockObjectsDetailed(")
    prepare = _extract_function(_read(DIRECTOR_PREPARE), "void HandleDirectorPrepareTake(")
    assert 'info["bboxMethod"] = bounds.method;' in detailed
    assert 'member["bboxMethod"] = bounds.method;' in prepare


def test_worker_play_refuses_a_loose_box() -> None:
    body = _extract_function(_read(DIRECTOR_PLAY), "bool TryGetTightBbox(")
    assert "return bounds.tight;" in body
    assert "bool tight = false;" in _read(BOUNDS)

    reader = _extract_function(_read(BOUNDS), "inline ObjectBounds ReadObjectBounds(")
    # Each tight branch sets the flag; the loose ones come after the last.
    assert reader.count("bounds.tight = true;") == 3
    assert reader.count('bounds.method = "tight_') == 3
    assert reader.rindex("bounds.tight = true;") < reader.index("obj->BoundingBox(")


def test_select_volume_measures_only_what_the_loose_box_leaves_open() -> None:
    # Whole statements in a row: an inverted condition would skip the objects
    # inside the volume or measure the ones already settled.
    assert (
        "ON_BoundingBox objBox = obj->BoundingBox(); "
        "if (objBox.IsValid() && selBox.IsDisjoint(objBox)) continue; "
        "if (!objBox.IsValid() || !selBox.Includes(objBox)) "
        "{ const ObjectBounds bounds = ReadObjectBounds(obj); "
        "inexact.Note(*obj, bounds); objBox = bounds.box; }"
    ) in _flat(_extract_function(_read(SELECTION), "void HandleSelect("))


def test_scene_capture_reads_new_breps_through_the_shared_reader() -> None:
    body = _extract_function(_read(SCENE_CAPTURE), "inline void CaptureObjectSceneFeatures(")
    instance = body.index("CRhinoInstanceObject::Cast(&obj)")
    sdk = body.index("obj.GetTightBoundingBox(bb)")
    shared = body.index("ReadObjectBounds(&obj)")
    assert instance < sdk < shared
    assert "bbValid = bounds.tight;" in body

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
    note = _flat(_extract_function(_read(INEXACT), "void Note("))
    assert note.index("if (bounds.tight || bounds.empty) return;") < note.index("++m_count;")
    write = _extract_function(_read(INEXACT), "void WriteTo(")
    for key in ("bboxInexactCount", "bboxInexactObjects"):
        assert f'data["{key}"]' in write

    for path, signature, target in (
        (BLOCKS, "void HandleBlockObjectsDetailed(", "inexact.WriteTo(wr.data);"),
        (BLOCKS, "void HandleBlockCompare(", "inexact.WriteTo(defJson);"),
        (SELECTION, "void HandleSelect(", "inexact.WriteTo(data);"),
        (ARRAY, "void HandlePolar(", "inexact.WriteTo(wr.data);"),
    ):
        body = _extract_function(_read(path), signature)
        assert target in body, signature
        if path != ARRAY:
            assert "inexact.Note(*obj, bounds);" in body, signature


@pytest.mark.parametrize(
    "signature, first_change",
    [
        ("void HandleBlockRebase(", "MutateDefinitionLocalFrame("),
        ("void HandleBlockRebaseRecursive(", "MutateDefinitionLocalFrame("),
    ],
)
def test_rebase_refuses_an_anchor_from_an_inexact_box(signature, first_change) -> None:
    body = _flat(_extract_function(_read(BLOCKS), signature))
    refused = body.index("if (inexact.Any()) throw std::invalid_argument(")
    assert body.index(", &inexact);") < refused
    assert refused < body.index("GetRebaseAnchorPoint(")
    assert refused < body.index(first_change)
    assert "inexact.Describe()" in body


@pytest.mark.parametrize(
    "signature, collector",
    [
        ("static ON_BoundingBox GetBlockDefinitionBoundingBox(", "inexact->NoteMissing(i, obj);"),
        ("void HandleBlockObjectsDetailed(", "inexact.NoteMissing(i, obj);"),
        ("void HandleBlockCompare(", "inexact.NoteMissing(i, obj);"),
    ],
)
def test_block_boxes_name_the_members_that_could_not_be_read(signature, collector) -> None:
    body = _flat(_extract_function(_read(BLOCKS), signature))
    # Skipping such a member without a word makes the box look complete.
    skipped = body.index("if (!obj || !obj->Geometry())")
    assert skipped < body.index(collector) < body.index("continue;", skipped)
    assert body.index(collector) < body.index("ReadObjectBounds(obj)")

    missing = _flat(_extract_function(_read(INEXACT), "void NoteMissing("))
    assert "++m_count;" in missing
    assert '{"bboxMethod", "missing"}' in missing
    assert '{"index", index}' in missing


def test_an_object_without_a_box_does_not_get_one_at_the_origin() -> None:
    capture = _flat(_extract_function(_read(DOCUMENT_HELPERS), "inline void CaptureObjectBounds("))
    assert "bbox.valid = bounds.box.IsValid(); if (bbox.valid) {" in capture
    box = _flat(_extract_function(_read(SERIALIZER), "nlohmann::json SerializeBBox("))
    assert box.index("if (!b.valid) return nullptr;") < box.index('"min"')


def test_distance_refuses_an_object_without_a_box() -> None:
    body = _flat(_extract_function(_read(MEASURE), "void HandleMeasureDistance("))
    for box, uuid in (("bb1", "fromUuid"), ("bb2", "toUuid")):
        refused = body.index(f"if (!{box}.IsValid()) throw std::runtime_error(")
        assert f"UuidToString({uuid})" in body[refused : body.index(";", refused)]
        assert refused < body.index(".ClosestPoint(")


@pytest.mark.parametrize(
    "signature", ["void HandleBlockRebase(", "void HandleBlockRebaseRecursive("]
)
def test_rebase_names_the_objects_before_it_says_there_is_no_box(signature) -> None:
    body = _flat(_extract_function(_read(BLOCKS), signature))
    # With every box unavailable both checks fail; only the first names anything.
    assert body.index("if (inexact.Any())") < body.index("has no valid geometry bounding box")
    # The box read back afterwards carries the same report.
    after = body.index("&inexactAfter)")
    assert body.index("MutateDefinitionLocalFrame(") < after
    assert after < body.index("inexactAfter.WriteTo(wr.data);")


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
        "referencePoints[s] = GetPolarReferencePoint(sources[s], inexact); }"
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
    serializer = _read(SERIALIZER)
    for signature in (
        "nlohmann::json SerializeObject(const ObjectSnapshot& obj)",
        "nlohmann::json SerializeGeometryDetailed(const GeometrySnapshot& snap)",
    ):
        assert 'j["bboxMethod"]' in _extract_function(serializer, signature)

    measure = _read(MEASURE)
    assert 'data["bboxMethod"]' in _extract_function(measure, "void HandleMeasureBbox(")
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
