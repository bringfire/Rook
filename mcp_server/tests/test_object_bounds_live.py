"""Live-Rhino tests: reported boxes fit the visible geometry.

Run:
    pytest -m requires_rhino mcp_server/tests/test_object_bounds_live.py

Rhino must be running with a RookNative built from this source; an older
installed plug-in reports the untrimmed box and fails these tests. Run them in
a throwaway session: the fresh_document fixture resets the document.
"""

from __future__ import annotations

from typing import Any

import pytest

from .conftest import fresh_document, _is_error  # noqa: F401 — fixture import


pytestmark = [pytest.mark.requires_rhino, pytest.mark.asyncio]


async def _ok(name: str, arguments: dict[str, Any]) -> dict[str, Any]:
    from rook.server import _mcp_tool_executor

    res = await _mcp_tool_executor(name, arguments)
    assert not _is_error(res), f"{name}({arguments!r}) failed: {res!r}"
    return res


_PRELUDE = """
import Rhino
import Rhino.Geometry as rg
doc = Rhino.RhinoDoc.ActiveDoc
W = rg.Plane.WorldXY
def solid_box(x0, x1, y0, y1, z0, z1):
    return rg.Box(W, rg.Interval(x0, x1), rg.Interval(y0, y1), rg.Interval(z0, z1)).ToBrep()
"""

# A box, a plate cut from a larger plane, and a drilled sphere. The sphere's
# widest points lie between its wires, so a wireframe box is far too small.
_BOX = "g = solid_box(0, 10, 0, 20, 0, 30)"
_CUT_PLATE = """
big = rg.PlaneSurface(W, rg.Interval(-50, 50), rg.Interval(-50, 50)).ToBrep()
pieces = big.Split(solid_box(-20, 20, -10, 10, -5, 5), 0.001)
g = min(pieces, key=lambda b: rg.AreaMassProperties.Compute(b).Area)
"""
_DRILLED_SPHERE = """
drill = rg.Cylinder(rg.Circle(rg.Point3d(0, 0, -20), 3), 40).ToBrep(True, True)
g = rg.Brep.CreateBooleanDifference(rg.Sphere(rg.Point3d.Origin, 10).ToBrep(), drill, 0.001)[0]
"""

_Z = (100 - 9) ** 0.5  # where the 3-radius drill leaves the 10-radius sphere


@pytest.mark.parametrize(
    "build, expected_min, expected_max",
    [
        pytest.param(_BOX, (0, 0, 0), (10, 20, 30), id="plain-box"),
        pytest.param(_CUT_PLATE, (-20, -10, 0), (20, 10, 0), id="cut-plate"),
        pytest.param(_DRILLED_SPHERE, (-10, -10, -_Z), (10, 10, _Z), id="drilled-sphere"),
    ],
)
async def test_box_fits_visible_geometry(
    fresh_document, build, expected_min, expected_max  # noqa: F811
) -> None:
    made = await _ok("rhino_execute", {"code": _PRELUDE + build + "\nprint(doc.Objects.AddBrep(g))"})
    object_id = str(made["output"]).strip().splitlines()[-1]

    measured = await _ok("rhino_measure_bbox", {"id": object_id})
    listed = next(
        o for o in (await _ok("rhino_objects", {"limit": 500}))["objects"] if o["id"] == object_id
    )
    detail = await _ok("rhino_geometry", {"id": object_id})

    for source, box, method in (
        ("rhino_measure_bbox", measured, measured["bboxMethod"]),
        ("rhino_objects", listed["bbox"], listed["bboxMethod"]),
        ("rhino_geometry", detail["bbox"], detail["bboxMethod"]),
    ):
        assert box["min"] == pytest.approx(expected_min, abs=0.01), source
        assert box["max"] == pytest.approx(expected_max, abs=0.01), source
        assert method == "tight_geometry", source


async def test_box_does_not_change_after_display_and_a_move(fresh_document) -> None:  # noqa: F811
    made = await _ok("rhino_execute", {"code": _PRELUDE + _DRILLED_SPHERE + """
object_id = doc.Objects.AddBrep(g)
move = rg.Transform.Rotation(1.1, rg.Vector3d(0.3, 0.7, 1), rg.Point3d(12, 0, 0))
_, back = move.TryGetInverse()
assert doc.Objects.Transform(object_id, move, True) == object_id
made = doc.Objects.FindId(object_id).CreateMeshes(
    rg.MeshType.Render, rg.MeshingParameters.FastRenderMesh, False)
assert made > 0, "no render meshes, so this would prove nothing"
assert doc.Objects.Transform(object_id, back, True) == object_id
assert len(doc.Objects.FindId(object_id).GetMeshes(rg.MeshType.Render)) > 0
print(object_id)
"""})
    object_id = str(made["output"]).strip().splitlines()[-1]
    measured = await _ok("rhino_measure_bbox", {"id": object_id})
    assert measured["min"] == pytest.approx((-10, -10, -_Z), abs=1e-4)
    assert measured["max"] == pytest.approx((10, 10, _Z), abs=1e-4)
