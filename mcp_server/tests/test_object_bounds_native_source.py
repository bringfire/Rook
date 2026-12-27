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

# An object's own BoundingBox(): obj->BoundingBox(), obj1->BoundingBox(), ...
_LOOSE_BOX = re.compile(r"\bobj\d?->BoundingBox\(")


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
        (ARRAY, "ON_3dPoint GetPolarReferencePoint(", "ReadObjectBounds(src).box.Center()"),
        (
            BLOCKS,
            "static ON_BoundingBox GetBlockDefinitionBoundingBox(",
            "ReadObjectBounds(obj).box",
        ),
        (BLOCKS, "void HandleBlockObjectsDetailed(", "ReadObjectBounds(obj)"),
        (BLOCKS, "void HandleBlockCompare(", "ReadObjectBounds(obj).box"),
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
        # The shared reader itself, for types whose SDK box is right.
        "ObjectBounds.h": 1,
        # Diagnostic: records what the SDK reports, next to the pose box.
        "DirectorFrame.cpp": 1,
        # Block instances in scene capture; the comment there gives the cost.
        "SceneGeometryCapture.h": 1,
    }
    found: dict[str, int] = {}
    for path in NATIVE.rglob("*"):
        if path.suffix not in (".cpp", ".h") or "vendor" in path.parts:
            continue
        hits = re.findall(
            r"\b\w*[oO]bj\w*(?:->|\.)GetTightBoundingBox\(", _read(path)
        )
        if hits:
            found[path.name] = len(hits)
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

    reader = _extract_function(_read(BOUNDS), "inline ObjectBounds ReadObjectBounds(")
    # Each tight branch sets the flag; the loose ones come after the last.
    assert reader.count("bounds.tight = true;") == 3
    assert reader.count('bounds.method = "tight_') == 3
    assert reader.rindex("bounds.tight = true;") < reader.index("obj->BoundingBox(")


def test_select_volume_measures_only_what_the_loose_box_leaves_open() -> None:
    body = _extract_function(_read(SELECTION), "void HandleSelect(")
    loose = body.index("ON_BoundingBox objBox = obj->BoundingBox();")
    skip = body.index("selBox.IsDisjoint(objBox)")
    inside = body.index("!selBox.Includes(objBox)")
    exact = body.index("objBox = ReadObjectBounds(obj).box;")
    assert loose < skip < inside < exact


def test_scene_capture_reads_new_breps_through_the_shared_reader() -> None:
    body = _extract_function(_read(SCENE_CAPTURE), "inline void CaptureObjectSceneFeatures(")
    instance = body.index("CRhinoInstanceObject::Cast(&obj)")
    sdk = body.index("obj.GetTightBoundingBox(bb)")
    shared = body.index("ReadObjectBounds(&obj)")
    assert instance < sdk < shared
    assert "bbValid = bounds.tight;" in body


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

    distance = tools["rhino_measure_distance"].description
    assert "bounding box" in distance.lower()
