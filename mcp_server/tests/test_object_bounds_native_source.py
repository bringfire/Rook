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
    ],
)
def test_handlers_do_not_read_the_loose_box(path, signature, reader) -> None:
    body = _extract_function(_read(path), signature)
    assert reader in body
    assert not _LOOSE_BOX.search(body)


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

    for name in ("rhino_measure_bbox", "rhino_objects", "rhino_selection", "rhino_geometry"):
        assert "bboxMethod" in tools[name].description, name

    bbox = tools["rhino_measure_bbox"].description
    assert "loose_fallback" in bbox
    assert "loose_block" in tools["rhino_objects"].description
    assert "loose_block" in tools["rhino_selection"].description

    distance = tools["rhino_measure_distance"].description
    assert "bounding box" in distance.lower()
