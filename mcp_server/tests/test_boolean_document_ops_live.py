"""Live-Rhino tests for ``rhino_boolean`` inputs and ``rhino_document_ops``.

Covers, against a real document:
  - ``deleteInputs: false`` (and the older ``keepOriginals: true``) keeps both
    inputs; the default deletes them. Both ignore the DeleteInput value that
    Rhino remembers for the user, and leave it as it is
  - a boolean leaves inputs that take no part, the selection and, when it
    fails, everything else alone, including what can be redone
  - ``targetId``/``toolIds`` subtracts the tools from the target
  - ``new`` and ``open`` refuse a document with unsaved changes and leave it
    alone, and refuse when the caller means a document that is not active
  - ``open`` accepts forward slashes
  - ``open`` refuses a file Rhino cannot read before Rhino raises a dialog or
    replaces the document, and still opens files from older Rhinos
  - ``save`` and ``save_copy`` that cannot work return a structured error with
    the reason at once instead of raising a dialog

Run:
    pytest -m requires_rhino mcp_server/tests/test_boolean_document_ops_live.py

The Rhino named by ROOK_RHINO_PORT and ROOK_RHINO_PROCESS_ID must run a
RookNative built from this source. The tests REPLACE its active document.
"""

from __future__ import annotations

import asyncio
import os
import struct
from pathlib import Path
from typing import Any

import pytest

from .conftest import (  # noqa: F401 — fixture import
    _is_error,
    fresh_document,
    named_test_rhino,
    reset_document,
)


pytestmark = [pytest.mark.requires_rhino, pytest.mark.asyncio]

# Target 10 x 10 x 10, tool 20 x 20 x 20 from (5, 5, 5): different sizes, so
# "target minus tool" and "tool minus target" have different volumes.
TARGET, TOOL, OVERLAP = 1000.0, 8000.0, 125.0


async def _tool(name: str, arguments: dict[str, Any]) -> Any:
    from rook.server import _mcp_tool_executor

    # A dialog would block Rhino until the request times out; fail long before.
    call = _mcp_tool_executor(name, {**arguments, "session": named_test_rhino()})
    return await asyncio.wait_for(call, timeout=20)


async def _script(code: str) -> str:
    result = await _tool("rhino_execute", {"code": code})
    assert not _is_error(result), result
    return result["output"].strip()


async def _boxes() -> tuple[str, str]:
    output = await _script(
        """
import Rhino
doc = Rhino.RhinoDoc.ActiveDoc
for name, a, b in (("target", 0, 10), ("tool", 5, 25)):
    attributes = Rhino.DocObjects.ObjectAttributes()
    attributes.Name = name
    box = Rhino.Geometry.BoundingBox(a, a, a, b, b, b)
    print(doc.Objects.AddBrep(Rhino.Geometry.Brep.CreateFromBox(box), attributes))
"""
    )
    target, tool = output.split()
    return target, tool


async def _volumes() -> dict[str, float]:
    output = await _script(
        """
import Rhino
for o in Rhino.RhinoDoc.ActiveDoc.Objects:
    print(o.Id, o.Geometry.GetVolume())
"""
    )
    return {line.split()[0]: float(line.split()[1]) for line in output.splitlines() if line.strip()}


async def _document() -> dict[str, Any]:
    output = await _script(
        "import Rhino\nd = Rhino.RhinoDoc.ActiveDoc\n"
        "print(d.RuntimeSerialNumber); print(d.Modified); print(d.Objects.Count); print(d.Path)"
    )
    serial, modified, count, path = output.splitlines()
    return {"serial": serial, "modified": modified == "True", "count": int(count), "path": path}


def _failure(result: Any, code: str) -> dict[str, Any]:
    assert _is_error(result), result
    data = result["data"]
    assert data["errorCode"] == code, data
    assert data["error"] and data["next_action"]
    return data


# --- rhino_boolean ------------------------------------------------------------


@pytest.mark.parametrize("keep", [{"deleteInputs": False}, {"keepOriginals": True}])
@pytest.mark.parametrize(
    ("operation", "expected"),
    [
        ("union", [TARGET + TOOL - OVERLAP]),
        ("difference", [TARGET - OVERLAP]),
        ("intersection", [OVERLAP]),
        ("split", [OVERLAP, TARGET - OVERLAP]),
    ],
)
async def test_boolean_keeps_inputs_when_asked(fresh_document, operation, expected, keep):
    target, tool = await _boxes()

    result = await _tool("rhino_boolean", {"operation": operation, "ids": [target, tool], **keep})

    assert not _is_error(result), result
    assert result["deletedOriginals"] is False
    volumes = await _volumes()
    assert volumes.pop(target) == pytest.approx(TARGET)
    assert volumes.pop(tool) == pytest.approx(TOOL)
    assert sorted(volumes) == sorted(result["resultIds"])
    assert sorted(volumes.values()) == pytest.approx(expected)


async def test_boolean_that_keeps_inputs_is_one_undo_step(fresh_document):
    target, tool = await _boxes()
    result = await _tool(
        "rhino_boolean", {"operation": "union", "ids": [target, tool], "deleteInputs": False}
    )
    assert not _is_error(result), result

    await _tool("rhino_document_ops", {"action": "undo"})

    assert sorted(await _volumes()) == sorted([target, tool])


async def _rhinos_union_deletes_inputs(options: str = "") -> bool:
    """Run Rhino's own BooleanUnion on two boxes of its own. True if it deleted them."""
    output = await _script(
        f"""
import Rhino
doc = Rhino.RhinoDoc.ActiveDoc
before = set(o.Id for o in doc.Objects)
ids = []
for a, b in ((300, 310), (305, 325)):
    box = Rhino.Geometry.BoundingBox(a, a, a, b, b, b)
    ids.append(doc.Objects.AddBrep(Rhino.Geometry.Brep.CreateFromBox(box)))
doc.Objects.UnselectAll()
Rhino.RhinoApp.RunScript("_-BooleanUnion{options} _SelId %s _SelId %s _Enter" % tuple(ids), False)
now = [o.Id for o in doc.Objects if o.Id not in before]
print(len([i for i in now if i not in ids]), len([i for i in now if i in ids]))
for i in now:
    doc.Objects.Delete(i, True)
"""
    )
    made, kept = output.split()
    assert made == "1", "Rhino's own union did not run"
    assert kept in ("0", "2")
    return kept == "0"


@pytest.mark.parametrize("remembered", ["Yes", "No"])
@pytest.mark.parametrize("delete_inputs", [True, False])
async def test_boolean_ignores_and_keeps_rhinos_delete_input(fresh_document, remembered, delete_inputs):
    boxes = await _boxes()
    original = "Yes" if await _rhinos_union_deletes_inputs() else "No"
    try:
        # What a user leaves behind by choosing DeleteInput on the command line.
        await _rhinos_union_deletes_inputs(f" _DeleteInput=_{remembered}")
        assert await _rhinos_union_deletes_inputs() is (remembered == "Yes")

        result = await _tool(
            "rhino_boolean", {"operation": "union", "ids": list(boxes), "deleteInputs": delete_inputs}
        )

        assert result["deletedOriginals"] is delete_inputs
        left = [] if delete_inputs else list(boxes)
        assert result["remainingInputIds"] == left
        assert sorted(await _volumes()) == sorted([*left, *result["resultIds"]])
        assert await _rhinos_union_deletes_inputs() is (remembered == "Yes")
    finally:
        await _rhinos_union_deletes_inputs(f" _DeleteInput=_{original}")


async def _add_box(low: float, high: float) -> str:
    return await _add_block((low, low, low), (high, high, high))


async def _add_block(low: tuple[float, ...], high: tuple[float, ...]) -> str:
    return await _script(
        f"""
import Rhino
box = Rhino.Geometry.BoundingBox(*{low + high})
print(Rhino.RhinoDoc.ActiveDoc.Objects.AddBrep(Rhino.Geometry.Brep.CreateFromBox(box)))
"""
    )


async def test_split_with_a_face_in_the_same_plane(fresh_document):
    """Rhino's split then also returns an empty piece, which no document accepts."""
    target = await _add_block((0, 0, 0), (10, 10, 10))
    beside = await _add_block((10, 2, 2), (20, 5, 5))
    through = await _add_block((-5, 5, -5), (15, 15, 15))

    nothing = await _tool("rhino_boolean", {"operation": "split", "ids": [target, beside]})
    assert _is_error(nothing), nothing
    assert "Nothing was changed" in str(nothing)
    assert sorted(await _volumes()) == sorted([target, beside, through])

    halves = await _tool("rhino_boolean", {"operation": "split", "ids": [target, beside, through]})
    assert not _is_error(halves), halves
    volumes = await _volumes()
    assert [volumes[i] for i in halves["resultIds"]] == pytest.approx([500, 500])


@pytest.mark.parametrize("operation", ["union", "difference", "intersection", "split"])
async def test_boolean_leaves_an_input_that_takes_no_part(fresh_document, operation):
    target, tool = await _boxes()
    apart = await _add_box(100, 110)

    result = await _tool("rhino_boolean", {"operation": operation, "ids": [target, tool, apart]})

    assert not _is_error(result), result
    left = [tool, apart] if operation == "split" else [apart]
    assert result["remainingInputIds"] == left
    assert sorted(await _volumes()) == sorted([*left, *result["resultIds"]])


@pytest.mark.parametrize("delete_inputs", [True, False])
async def test_union_leaves_an_input_that_only_comes_close(fresh_document, delete_inputs):
    """The sphere's bounding box overlaps the first box; the sphere touches nothing."""
    first = await _add_block((0, 0, 0), (10, 10, 10))
    second = await _add_block((5, 5, 5), (15, 15, 15))
    inside = await _add_block((1, 1, 1), (2, 2, 2))
    sphere = await _script(
        "import Rhino\nG = Rhino.Geometry\n"
        "print(Rhino.RhinoDoc.ActiveDoc.Objects.AddBrep(G.Sphere(G.Point3d(-0.8, -0.8, 5), 1).ToBrep()))"
    )
    ids = [first, second, inside, sphere]

    result = await _tool(
        "rhino_boolean", {"operation": "union", "ids": ids, "deleteInputs": delete_inputs}
    )

    assert not _is_error(result), result
    assert result["remainingInputIds"] == ([sphere] if delete_inputs else ids)
    volumes = await _volumes()
    assert [volumes[i] for i in result["resultIds"]] == pytest.approx([1875])
    assert len(volumes) == len(result["remainingInputIds"]) + 1


async def test_union_replaces_an_input_that_took_in_another(fresh_document):
    """The third block touches nothing, but the fourth one inside it becomes part of it."""
    ids = [
        await _add_block((0, 0, 0), (10, 10, 10)),
        await _add_block((5, 5, 5), (15, 15, 15)),
        await _add_block((20, 0, 0), (30, 10, 10)),
        await _add_block((22, 2, 2), (24, 4, 4)),
    ]

    result = await _tool("rhino_boolean", {"operation": "union", "ids": ids, "deleteInputs": True})

    assert not _is_error(result), result
    assert result["remainingInputIds"] == []
    volumes = await _volumes()
    assert set(volumes) == set(result["resultIds"])
    assert sorted(volumes.values()) == pytest.approx([1000, 1875])


@pytest.mark.parametrize("delete_inputs", [True, False])
@pytest.mark.parametrize("inner_first", [False, True])
@pytest.mark.parametrize("step", [0.6, 0.9, 1.0, 1.1, 1.3, 1.9])
async def test_union_of_two_nearly_equal_nested_blocks(fresh_document, step, inner_first, delete_inputs):
    """Up to a step of about the tolerance both are as good as equal to the one piece they become."""
    await _script("import Rhino\nRhino.RhinoDoc.ActiveDoc.ModelAbsoluteTolerance = 0.01")
    low, high = step * 0.01, 10 - step * 0.01
    nested = [
        await _add_block((50, 0, 0), (60, 10, 10)),
        await _add_block((50 + low, low, low), (50 + high, high, high)),
    ]
    meeting = [
        await _add_block((0, 0, 0), (10, 10, 10)),
        await _add_block((5, 5, 5), (15, 15, 15)),
    ]
    ids = [*meeting, *(reversed(nested) if inner_first else nested)]

    result = await _tool(
        "rhino_boolean", {"operation": "union", "ids": ids, "deleteInputs": delete_inputs}
    )

    assert not _is_error(result), result
    left = [] if delete_inputs else ids
    assert result["remainingInputIds"] == left
    volumes = await _volumes()
    assert sorted(volumes) == sorted([*left, *result["resultIds"]])
    assert sorted(volumes[i] for i in result["resultIds"]) == pytest.approx([1000, 1875])


CONTACTS = {
    "corner": ((-5, -5, -5), (0, 0, 0)),
    "edge": ((-5, -5, 0), (0, 0, 10)),
    "face": ((10, 0, 0), (20, 10, 10)),
    "part of a face": ((-5, 2, 2), (0, 8, 8)),
}


@pytest.mark.parametrize("contact", CONTACTS)
@pytest.mark.parametrize(("operation", "expected"), [("difference", 875), ("intersection", 125)])
async def test_boolean_leaves_a_tool_that_only_touches(fresh_document, operation, expected, contact):
    target = await _add_block((0, 0, 0), (10, 10, 10))
    tool = await _add_block((5, 5, 5), (15, 15, 15))
    touching = await _add_block(*CONTACTS[contact])

    result = await _tool("rhino_boolean", {"operation": operation, "ids": [target, tool, touching]})

    if operation == "intersection" and contact in ("edge", "part of a face"):
        if await _script("import Rhino\nprint(Rhino.RhinoApp.ExeVersion)") == "8":
            # Rhino 8 itself finds no intersection with such a tool.
            assert _is_error(result), result
            assert "Nothing was changed" in str(result)
            assert sorted(await _volumes()) == sorted([target, tool, touching])
            return
    assert not _is_error(result), result
    assert result["remainingInputIds"] == [touching]
    volumes = await _volumes()
    assert volumes.pop(touching) > 0
    assert list(volumes) == result["resultIds"]
    assert list(volumes.values()) == pytest.approx([expected])


@pytest.mark.parametrize("contact", CONTACTS)
async def test_difference_with_a_tool_that_only_touches_changes_nothing(fresh_document, contact):
    ids = [await _add_block((0, 0, 0), (10, 10, 10)), await _add_block(*CONTACTS[contact])]

    result = await _tool("rhino_boolean", {"operation": "difference", "ids": ids})

    assert _is_error(result), result
    assert "Nothing was changed" in str(result)
    assert sorted(await _volumes()) == sorted(ids)


@pytest.mark.parametrize(
    ("nested", "cut"),
    [
        (((2, 2, 2), (4, 4, 4)), False),  # Rhino does not cut this one out
        (((2, 2, 2), (5, 5, 5)), False),  # nor this one, which touches the other tool
        (((2, 2, 2), (6, 6, 6)), True),
        (((0, 2, 2), (4, 4, 4)), True),
    ],
)
async def test_difference_deletes_a_tool_inside_only_if_it_was_cut_out(fresh_document, nested, cut):
    target = await _add_block((0, 0, 0), (10, 10, 10))
    tool = await _add_block((5, 5, 5), (15, 15, 15))
    inside = await _add_block(*nested)

    result = await _tool("rhino_boolean", {"operation": "difference", "ids": [target, tool, inside]})

    assert not _is_error(result), result
    volumes = await _volumes()
    assert (sum(volumes[i] for i in result["resultIds"]) < 874) is cut
    assert result["remainingInputIds"] == ([] if cut else [inside])


# A tube, wall 3.9 to 4, whose end at z = 10 is one curved face: 10 on both rims
# and 10 + height between them. The surface is a square degree 4 patch, so the
# face is a thin ring in it.
TUBE = """
from itertools import combinations
OUT, IN, HALF = 4.0, 3.9, 4.05
def blossom(power, j):
    picks = list(combinations([HALF] * j + [-HALF] * (4 - j), power))
    total = 0.0
    for pick in picks:
        product = 1.0
        for value in pick: product *= value
        total += product
    return total / len(picks)
def ring(height):
    a, b = IN ** 2, OUT ** 2
    patch = NurbsSurface.Create(3, False, 5, 5, 5, 5)
    for knots in (patch.KnotsU, patch.KnotsV):
        for n in range(8): knots[n] = 0.0 if n < 4 else 1.0
    for i in range(5):
        for j in range(5):
            x2, y2, x4, y4 = blossom(2, i), blossom(2, j), blossom(4, i), blossom(4, j)
            z = 10 + 4 * height / (b - a) ** 2 * ((a + b) * (x2 + y2) - a * b - x4 - 2 * x2 * y2 - y4)
            patch.Points.SetPoint(i, j, Point3d(HALF * (i - 2) / 2, HALF * (j - 2) / 2, z))
    brep = Brep()
    face = brep.Faces.Add(brep.AddSurface(patch))
    for r, inner in ((OUT, False), (IN, True)):
        rim = Circle(Point3d(0, 0, 10), r).ToNurbsCurve()
        trim = Circle(Plane(Point3d(0.5, 0.5, 0), Vector3d.ZAxis), r / (2 * HALF)).ToNurbsCurve()
        if inner: trim.Reverse()
        vertex = brep.Vertices.Add(rim.PointAtStart, 0.0)
        edge = brep.Edges.Add(vertex, vertex, brep.AddEdgeCurve(rim), 0.0)
        loop = brep.Loops.Add(BrepLoopType.Inner if inner else BrepLoopType.Outer, face)
        brep.Trims.Add(edge, inner, loop, brep.AddTrimCurve(trim)).TrimType = BrepTrimType.Boundary
    brep.SetTolerancesBoxesAndFlags()
    return brep
def tube(height, other_end):
    low, high = min(10, other_end), max(10, other_end)
    walls = [Brep.CreateFromSurface(Cylinder(Circle(Point3d(0, 0, low), r), high - low).ToNurbsSurface())
             for r in (OUT, IN)]
    rims = [Circle(Point3d(0, 0, other_end), r).ToNurbsCurve() for r in (OUT, IN)]
    return Brep.JoinBreps([ring(height), Brep.CreatePlanarBreps(rims, 0.001)[0]] + walls, 0.01)[0]
"""


async def _add(*shapes: str) -> list[str]:
    """Adds RhinoCommon shapes, given as expressions, to a document with tolerance 0.01."""
    output = await _script(
        # Named one by one: scripts in Rhino 8 get nothing from "import *" here.
        "from Rhino.Geometry import (AreaMassProperties, BoundingBox, Brep, BrepLoopType,\n"
        "    BrepTrimType, Circle, Cylinder, NurbsSurface, Plane, Point3d, Vector3d)\nimport Rhino\n"
        "doc = Rhino.RhinoDoc.ActiveDoc\ndoc.ModelAbsoluteTolerance = 0.01\n"
        "def block(a, b): return Brep.CreateFromBox(BoundingBox(Point3d(*a), Point3d(*b)))\n"
        "def cylinder(x, y, r, a, b):\n"
        "    circle = Circle(Plane(Point3d(x, y, a), Vector3d.XAxis, Vector3d.YAxis), r)\n"
        "    return Cylinder(circle, b - a).ToBrep(True, True)\n"
        "def dished(depth, other_end):  # a block whose face at z = 10 is a dish with a straight rim\n"
        "    grid = [Point3d(x * 10 / 3.0, y * 10 / 3.0, 10 - (depth if 0 < x < 3 and 0 < y < 3 else 0))\n"
        "            for x in range(4) for y in range(4)]\n"
        "    dish = NurbsSurface.CreateFromPoints(grid, 4, 4, 3, 3).ToBrep()\n"
        "    sides = block((0, 0, min(10, other_end)), (10, 10, max(10, other_end)))\n"
        "    flat = [f.DuplicateFace(False) for f in sides.Faces\n"
        "            if abs(AreaMassProperties.Compute(f).Centroid.Z - 10) > 0.1]\n"
        "    return Brep.JoinBreps(flat + [dish], 0.01)[0]\n"
        + TUBE
        + "".join(f"print(doc.Objects.AddBrep({shape}))\n" for shape in shapes)
    )
    return output.split()


@pytest.mark.parametrize(
    ("target", "tool", "removed"),
    [
        ("block((0, 0, 0), (10, 10, 10))", "block((9.985, 0, 0), (11, 10, 10))", 1.5),
        # Vertices, edges and box stay the same; only the curved face moves.
        ("dished(2, 0)", "dished(3, 15)", 25),
        ("tube(0.5, 0)", "tube(0.2, 15)", 0.496),
    ],
    ids=["thin slice", "deeper dish", "thin ring"],
)
async def test_difference_that_changes_little_is_a_change(fresh_document, target, tool, removed):
    ids = await _add(target, tool)
    before = (await _volumes())[ids[0]]

    result = await _tool("rhino_boolean", {"operation": "difference", "ids": ids})

    assert not _is_error(result), result
    assert result["remainingInputIds"] == []
    volumes = await _volumes()
    assert list(volumes) == result["resultIds"]
    assert before - sum(volumes.values()) == pytest.approx(removed, abs=0.01)


async def test_union_leaves_a_block_just_beside_a_cylinder(fresh_document):
    """The seam of A is 0.015 from C, so all of A's vertices are, but A is not inside C."""
    a, b, c = await _add(
        "cylinder(0, 0, 5, 0, 10)",
        "cylinder(2, -4, 4, 3, 7)",
        "block((5.015, -0.5, -1), (6, 0.5, 11))",
    )

    result = await _tool("rhino_boolean", {"operation": "union", "ids": [a, b, c]})

    assert not _is_error(result), result
    assert result["remainingInputIds"] == [c]
    volumes = await _volumes()
    assert volumes.pop(c) == pytest.approx(0.985 * 12)
    assert list(volumes) == result["resultIds"]


async def test_union_keeps_an_untouched_object_with_a_thin_ring_face(fresh_document):
    a, b, tube = await _add(
        "block((-1, -1, 2), (1, 1, 4))", "block((0, 0, 3), (2, 2, 5))", "tube(0.5, 0)"
    )

    result = await _tool("rhino_boolean", {"operation": "union", "ids": [a, b, tube]})

    assert not _is_error(result), result
    assert result["remainingInputIds"] == [tube]
    assert sorted(await _volumes()) == sorted([tube, *result["resultIds"]])


async def test_boolean_result_has_the_targets_attributes(fresh_document):
    target, tool = await _boxes()

    result = await _tool("rhino_boolean", {"operation": "difference", "ids": [target, tool]})

    assert await _script(
        f"import Rhino, System\nprint(Rhino.RhinoDoc.ActiveDoc.Objects.FindId(System.Guid('{result['resultIds'][0]}')).Name)"
    ) == "target"


async def test_boolean_does_not_delete_a_locked_input(fresh_document):
    target, tool = await _boxes()
    await _script(
        f"import Rhino, System\nRhino.RhinoDoc.ActiveDoc.Objects.Lock(System.Guid('{tool}'), True)"
    )

    refused = await _tool("rhino_boolean", {"operation": "difference", "ids": [target, tool]})
    assert _is_error(refused), refused
    assert tool in str(refused)
    assert sorted(await _volumes()) == sorted([target, tool])

    kept = await _tool(
        "rhino_boolean", {"operation": "difference", "ids": [target, tool], "deleteInputs": False}
    )
    assert not _is_error(kept), kept
    assert sorted(await _volumes()) == sorted([target, tool, *kept["resultIds"]])


@pytest.mark.parametrize("delete_inputs", [True, False])
@pytest.mark.parametrize("operation", ["union", "difference", "intersection", "split"])
async def test_boolean_without_a_result_changes_nothing(fresh_document, operation, delete_inputs):
    target, tool = await _boxes()
    apart = await _add_box(100, 110)
    # Something to redo, and a selection.
    undone = await _add_box(200, 210)
    state = """
import Rhino
doc = Rhino.RhinoDoc.ActiveDoc
print(sorted(str(o.Id) for o in doc.Objects), sorted(str(o.Id) for o in doc.Objects.GetSelectedObjects(False, False)))
"""
    await _script("import Rhino\nRhino.RhinoApp.RunScript('_-Undo', False)")
    await _script(
        f"import Rhino, System\nRhino.RhinoDoc.ActiveDoc.Objects.Select(System.Guid('{tool}'))"
    )
    before = await _script(state)
    assert undone not in before and tool in before.split("] [")[1]

    result = await _tool(
        "rhino_boolean", {"operation": operation, "ids": [target, apart], "deleteInputs": delete_inputs}
    )

    assert _is_error(result), result
    assert await _script(state) == before
    await _script("import Rhino\nRhino.RhinoApp.RunScript('_-Redo', False)")
    assert undone in await _script(state)


async def test_difference_takes_target_and_tools(fresh_document):
    target, tool = await _boxes()

    result = await _tool(
        "rhino_boolean",
        {"operation": "difference", "targetId": tool, "toolIds": [target], "deleteInputs": False},
    )

    assert not _is_error(result), result
    volumes = await _volumes()
    assert [volumes[i] for i in result["resultIds"]] == pytest.approx([TOOL - OVERLAP])


async def test_boolean_refuses_contradicting_fields(fresh_document):
    target, tool = await _boxes()

    result = await _tool(
        "rhino_boolean",
        {"operation": "union", "ids": [target, tool], "deleteInputs": True, "keepOriginals": True},
    )

    assert _is_error(result), result
    assert sorted(await _volumes()) == sorted([target, tool])


# --- rhino_document_ops -------------------------------------------------------


async def test_new_refuses_unsaved_changes_and_keeps_them(fresh_document):
    await _boxes()
    before = await _document()

    result = await _tool("rhino_document_ops", {"action": "new"})

    _failure(result, "unsaved_changes")
    assert await _document() == before


@pytest.mark.parametrize("same_file", [True, False])
async def test_open_refuses_unsaved_changes_and_keeps_them(fresh_document, tmp_path, same_file):
    await _boxes()
    current, other = tmp_path / "current.3dm", tmp_path / "other.3dm"
    for action, path in (("save_copy", other), ("save", current)):
        saved = await _tool("rhino_document_ops", {"action": action, "path": str(path)})
        assert not _is_error(saved), saved
    await _add_box(100, 110)
    before = await _document()
    assert before["modified"] and before["count"] == 3

    result = await _tool(
        "rhino_document_ops", {"action": "open", "path": str(current if same_file else other)}
    )

    _failure(result, "unsaved_changes")
    assert await _document() == before


async def test_leave_to_discard_holds_for_the_named_document_only(fresh_document, tmp_path):
    """Director drops the changes in its own scratch copies this way."""
    from rook.bridge import call_rhino

    await _boxes()
    current, other = tmp_path / "current.3dm", tmp_path / "other.3dm"
    for action, path in (("save_copy", other), ("save", current)):
        saved = await _tool("rhino_document_ops", {"action": action, "path": str(path)})
        assert not _is_error(saved), saved
    await _add_box(100, 110)
    before = await _document()
    port = int(os.environ["ROOK_RHINO_PORT"])

    async def open_other(discard_in):
        request = {"path": str(other), "discardChangesIn": str(discard_in)}
        return await call_rhino("/document/open", "POST", request, port=port)

    refused = await open_other(other)
    _failure(refused, "unsaved_changes")
    assert await _document() == before

    opened = await open_other(str(current).replace("\\", "/"))
    assert opened.get("success") is True, opened
    after = await _document()
    assert os.path.normcase(after["path"]) == os.path.normcase(str(other))
    assert after["count"] == 2
    await reset_document()  # release the file


@pytest.mark.parametrize("meant, code", [
    ("closed", "stale_document_serial"),
    ("open but not active", "document_not_active"),
])
@pytest.mark.parametrize("action", ["new", "open"])
async def test_replacing_a_document_that_is_not_active_is_refused(fresh_document, tmp_path, action, meant, code):
    """A chat keeps the serial number of its own document. The user may be in another one by now."""
    from rook.bridge import call_rhino

    await _boxes()
    path = tmp_path / "saved.3dm"
    saved = await _tool("rhino_document_ops", {"action": "save", "path": str(path)})
    assert not _is_error(saved), saved
    before = await _document()
    serial = 4000000000
    if meant == "open but not active":
        # Kept in sticky: without a reference Python frees the document at some point.
        serial = int(
            await _script(
                "import Rhino, scriptcontext\ndoc = Rhino.RhinoDoc.CreateHeadless(None)\n"
                "scriptcontext.sticky['rook_test_doc'] = doc\nprint(doc.RuntimeSerialNumber)"
            )
        )
    port = int(os.environ["ROOK_RHINO_PORT"])
    request = {"path": str(path)} if action == "open" else {}

    try:
        refused = await call_rhino(
            f"/document/{action}", "POST", {**request, "documentSerialNumber": serial}, port=port
        )
        _failure(refused, code)
        assert await _document() == before
    finally:
        if meant == "open but not active":
            await _script("import scriptcontext\nscriptcontext.sticky.pop('rook_test_doc').Dispose()")

    accepted = await call_rhino(
        f"/document/{action}", "POST", {**request, "documentSerialNumber": int(before["serial"])}, port=port
    )
    assert accepted.get("success") is True, accepted
    await reset_document()  # release the file


async def test_open_of_a_missing_file_is_a_structured_error(fresh_document, tmp_path):
    before = await _document()
    path = str(tmp_path / "missing.3dm")

    result = await _tool("rhino_document_ops", {"action": "open", "path": path})

    assert path in _failure(result, "file_not_found")["error"]
    assert await _document() == before


async def test_new_replaces_a_saved_document(fresh_document, tmp_path):
    await _boxes()
    before = await _document()
    saved = await _tool("rhino_document_ops", {"action": "save", "path": str(tmp_path / "a.3dm")})
    assert not _is_error(saved), saved

    result = await _tool("rhino_document_ops", {"action": "new"})

    assert not _is_error(result), result
    after = await _document()
    assert after["serial"] != before["serial"]
    assert after["count"] == 0


@pytest.mark.parametrize("slashes", ["forward", "back", "mixed"])
async def test_open_accepts_any_slashes(fresh_document, tmp_path, slashes):
    await _boxes()
    path = str(tmp_path / "with space.3dm")
    saved = await _tool("rhino_document_ops", {"action": "save", "path": path})
    assert not _is_error(saved), saved
    await reset_document()
    assert (await _document())["count"] == 0
    asked = {
        "back": path,
        "forward": path.replace("\\", "/"),
        "mixed": path.replace("\\", "/", 2),
    }[slashes]

    result = await _tool("rhino_document_ops", {"action": "open", "path": asked})

    assert not _is_error(result), result
    assert result["objectCount"] == 2
    assert os.path.normcase((await _document())["path"]) == os.path.normcase(path)
    await reset_document()  # release the file


async def _saved_boxes(tmp_path: Path) -> bytes:
    """Save two boxes, leave that document active and return its file's bytes."""
    await _boxes()
    path = tmp_path / "current.3dm"
    saved = await _tool("rhino_document_ops", {"action": "save", "path": str(path)})
    assert not _is_error(saved), saved
    return path.read_bytes()


def _length_size(data: bytes) -> int:
    """How many bytes a length takes in a .3dm file."""
    return 8 if int(data[24:32]) >= 50 else 4


def _table(data: bytes, typecode: int, start: int = 32) -> tuple[int, int]:
    """Where a table of a .3dm file, or a record in the table at `start`, starts and ends."""
    size = _length_size(data)
    while start < len(data):
        found = struct.unpack_from("<I", data, start)[0]
        length = int.from_bytes(data[start + 4 : start + 4 + size], "little")
        # A code with the highest bit has a value there and nothing after it.
        end = start + 4 + size + (0 if found & 0x80000000 else length)
        if found == typecode:
            return start, end
        start = end
    raise AssertionError(f"no table {typecode:#x}")


PROPERTIES, SETTINGS, GEOMETRY = 0x10000014, 0x10000015, 0x10000013
HISTORY, USER, END_MARK = 0x10000026, 0x10000017, 0x7FFF


def _cut_in_geometry(data: bytes) -> bytes:
    return data[: sum(_table(data, GEOMETRY)) // 2]


def _newer(data: bytes) -> bytes:
    """The same file, marked as saved by the next Rhino version."""
    return data[:24] + b"%8d" % (int(data[24:32]) + 10) + data[32:]


def _zero_filled(data: bytes, typecode: int) -> bytes:
    """An interrupted download that reserved the full size and ends after this table's length."""
    return data[: _table(data, typecode)[0] + 4 + _length_size(data)].ljust(len(data), b"\0")


def _without(data: bytes, *typecodes: int) -> bytes:
    """A complete file that never had these tables: its end mark holds its length."""
    for typecode in typecodes:
        start, end = _table(data, typecode)
        data = data[:start] + data[end:]
    size = _length_size(data)
    assert _table(data, END_MARK)[1] == len(data)
    return data[:-size] + len(data).to_bytes(size, "little")


def _written_by(data: bytes, opennurbs: int) -> bytes:
    """The same file, marked as written by this version of openNURBS."""
    size = _length_size(data)
    record = _table(data, 0xA0000026, _table(data, PROPERTIES)[0] + 4 + size)[0]
    return data[: record + 4] + opennurbs.to_bytes(size, "little") + data[record + 4 + size :]


def _garbled_geometry(data: bytes) -> bytes:
    """Damage inside a table, which only shows when Rhino reads the objects."""
    first = _table(data, GEOMETRY)[0] + 4 + _length_size(data)
    assert struct.unpack_from("<I", data, first)[0] == 0x20008070  # an object
    return data[:first] + struct.pack("<I", 0x20005A70) + data[first + 4 :]


async def _open_bytes(path: Path, data: bytes) -> Any:
    path.write_bytes(data)
    return await _tool("rhino_document_ops", {"action": "open", "path": str(path)})


async def _opened(before: dict[str, Any], path: Path, count: int = 2) -> dict[str, Any]:
    """Assert that `path` has replaced the document `before`, and return the new one.

    Every file here holds the same boxes, so the count alone would not show it.
    """
    after = await _document()
    assert after["serial"] != before["serial"]
    assert after["count"] == count
    if path.suffix == ".3dm":
        assert os.path.normcase(after["path"]) == os.path.normcase(str(path))
    else:
        assert after["path"] == "None"  # Rhino opens a backup as a document without a name
    return after


@pytest.mark.parametrize(
    ("damage", "code"),
    [
        (lambda data: b"This is not a Rhino file.\r\n" * 20, "not_a_rhino_file"),
        (lambda data: b"", "not_a_rhino_file"),
        (lambda data: bytes(5000), "not_a_rhino_file"),
        (lambda data: data[:32], "not_a_rhino_file"),
        (lambda data: data[:100], "file_damaged"),
        (_cut_in_geometry, "file_damaged"),
        # Rhino also gives up when only the history table is missing.
        (lambda data: data[: _table(data, GEOMETRY)[1]], "file_damaged"),
        # An interrupted download that reserved the full size.
        (lambda data: _cut_in_geometry(data).ljust(len(data), b"\0"), "file_damaged"),
        (lambda data: _zero_filled(data, GEOMETRY), "file_damaged"),
        (lambda data: _zero_filled(data, HISTORY), "file_damaged"),
        (lambda data: _without(data, GEOMETRY), "file_damaged"),
        (lambda data: _without(data, HISTORY), "file_damaged"),
        (lambda data: _without(data, GEOMETRY, HISTORY), "file_damaged"),
        (lambda data: _without(data, SETTINGS), "file_damaged"),
        (lambda data: _without(data, PROPERTIES), "file_damaged"),
        (_newer, "newer_rhino_file"),
    ],
    ids=["text", "empty", "zeros", "header-only", "cut-in-header", "cut-in-geometry",
         "cut-before-history", "zero-filled", "zero-filled-geometry", "zero-filled-history",
         "no-geometry", "no-history", "no-tables", "no-settings", "no-properties", "newer"],
)
async def test_open_refuses_a_file_rhino_cannot_read(fresh_document, tmp_path, damage, code):
    data = damage(await _saved_boxes(tmp_path))
    before = await _document()
    assert before["count"] == 2 and before["path"] and not before["modified"]

    result = await _open_bytes(tmp_path / "bad.3dm", data)

    _failure(result, code)
    assert await _document() == before
    await reset_document()  # release the file


@pytest.mark.parametrize("extension", [".3dmbak", ".3dm.bak", ".3DM.BAK"])
async def test_open_checks_a_backup_file_too(fresh_document, tmp_path, extension):
    data = await _saved_boxes(tmp_path)
    before = await _document()

    _failure(await _open_bytes(tmp_path / f"cut{extension}", _cut_in_geometry(data)), "file_damaged")
    assert await _document() == before
    _failure(await _open_bytes(tmp_path / f"bad{extension}", b"no Rhino file"), "not_a_rhino_file")
    assert await _document() == before

    opened = await _open_bytes(tmp_path / f"good{extension}", data)
    assert not _is_error(opened), opened
    assert opened["objectCount"] == 2
    await _opened(before, tmp_path / f"good{extension}")
    await reset_document()  # release the file


@pytest.mark.parametrize("name", ["empty.3dm", "empty.3dmbak", "empty_RhinoAutosave.3dm"])
async def test_open_of_a_file_without_objects_is_no_failure(fresh_document, tmp_path, name):
    path = tmp_path / "blank.3dm"
    saved = await _tool("rhino_document_ops", {"action": "save_copy", "path": str(path)})
    assert not _is_error(saved), saved
    await _saved_boxes(tmp_path)
    before = await _document()

    result = await _open_bytes(tmp_path / name, path.read_bytes())

    assert not _is_error(result), result
    assert result["objectCount"] == 0
    await _opened(before, tmp_path / name, count=0)
    await reset_document()  # release the file


async def test_open_names_the_unreadable_file_before_the_unsaved_changes(fresh_document, tmp_path):
    """Saving first would not help."""
    await _boxes()
    before = await _document()
    assert before["modified"]

    _failure(await _open_bytes(tmp_path / "bad.3dm", b"no Rhino file"), "not_a_rhino_file")

    assert await _document() == before


async def test_open_refuses_a_file_in_use(fresh_document, tmp_path):
    import ctypes

    await _saved_boxes(tmp_path)
    before = await _document()
    path = tmp_path / "in use.3dm"
    path.write_bytes((tmp_path / "current.3dm").read_bytes())
    kernel32 = ctypes.windll.kernel32
    kernel32.CreateFileW.restype = ctypes.c_void_p
    # Open for reading, shared with nobody.
    handle = kernel32.CreateFileW(str(path), 0x80000000, 0, None, 3, 0, None)
    assert handle != ctypes.c_void_p(-1).value
    try:
        result = await _tool("rhino_document_ops", {"action": "open", "path": str(path)})
    finally:
        kernel32.CloseHandle(ctypes.c_void_p(handle))

    _failure(result, "file_not_readable")
    assert await _document() == before
    await reset_document()  # release the file


@pytest.mark.parametrize("fails_from", ["header", "history", "after-history"])
async def test_open_does_not_blame_the_file_when_reading_it_fails(fresh_document, tmp_path, fails_from):
    """A locked part of a file stands in for a network drive that stops answering."""
    import ctypes

    # Enough data behind the history table that the check reads all it needs before that.
    await _script('import Rhino\nRhino.RhinoDoc.ActiveDoc.Strings.SetString("long", "x" * 60000)')
    data = await _saved_boxes(tmp_path)
    before = await _document()
    path = tmp_path / "remote.3dm"
    path.write_bytes(data)
    history = _table(data, HISTORY)
    start = {"header": 0, "history": history[0], "after-history": history[1] + 16384}[fails_from]
    assert start < len(data)

    kernel32 = ctypes.windll.kernel32
    kernel32.CreateFileW.restype = ctypes.c_void_p
    handle = ctypes.c_void_p(kernel32.CreateFileW(str(path), 0x80000000, 7, None, 3, 0, None))
    assert handle.value != ctypes.c_void_p(-1).value
    try:
        assert kernel32.LockFile(handle, start, 0, len(data) - start, 0)
        result = await _tool("rhino_document_ops", {"action": "open", "path": str(path)})
    finally:
        kernel32.CloseHandle(handle)

    failure = _failure(result, "file_not_readable")
    assert "may be fine" in failure["next_action"]
    assert await _document() == before

    # Nothing was wrong with the file.
    opened = await _tool("rhino_document_ops", {"action": "open", "path": str(path)})
    assert not _is_error(opened), opened
    assert "warning" not in opened
    await _opened(before, path)
    await reset_document()  # release the file


@pytest.mark.parametrize(
    ("damage", "warns"),
    [
        (lambda data: data[: _table(data, HISTORY)[1]], True),
        (lambda data: data[:-1], True),
        # Only the length in the end mark tells that this is not the whole file.
        (lambda data: data[: _table(data, USER)[0]] + data[_table(data, USER)[1] :], True),
        (lambda data: _without(data, USER), False),
        (lambda data: bytes(512) + data, False),
        (lambda data: data + bytes(512), False),
    ],
    ids=["cut-after-history", "cut-last-byte", "user-table-lost", "no-user-table",
         "bytes-before", "bytes-after"],
)
async def test_open_warns_when_a_part_is_missing(fresh_document, tmp_path, damage, warns):
    """Rhino reads the geometry of all these files, so none is refused."""
    data = damage(await _saved_boxes(tmp_path))
    before = await _document()

    result = await _open_bytes(tmp_path / "other.3dm", data)

    assert not _is_error(result), result
    assert result["objectCount"] == 2
    assert ("missing or damaged" in result.get("warning", "")) is warns
    await _opened(before, tmp_path / "other.3dm")
    await reset_document()  # release the file


@pytest.mark.parametrize("name", ["bad.3dm", "bad.3dmbak"])
async def test_open_reports_damage_that_only_rhino_finds(fresh_document, tmp_path, name):
    """The tables are complete, so Rhino is asked. It then shows an empty document."""
    data = await _saved_boxes(tmp_path)

    result = await _open_bytes(tmp_path / name, _garbled_geometry(data))

    failure = _failure(result, "open_failed")
    assert "empty" in failure["error"]
    assert str(tmp_path / "current.3dm") in failure["next_action"]
    after = await _document()
    assert after["count"] == 0 and after["path"] == "None"


async def test_open_reads_early_version_4_files_without_history(fresh_document, tmp_path):
    """The history table came with openNURBS 200601180, later than version 4 of the format."""
    await _saved_boxes(tmp_path)
    source = tmp_path / "v4.3dm"
    await _script(
        "import Rhino\noptions = Rhino.FileIO.FileWriteOptions()\noptions.FileVersion = 4\n"
        "options.UpdateDocumentPath = False\noptions.SuppressDialogBoxes = True\n"
        f'assert Rhino.RhinoDoc.ActiveDoc.WriteFile("{source.as_posix()}", options)'
    )
    data = _without(source.read_bytes(), HISTORY)
    before = await _document()

    _failure(await _open_bytes(tmp_path / "later.3dm", _written_by(data, 200601180)), "file_damaged")
    assert await _document() == before

    result = await _open_bytes(tmp_path / "early.3dm", _written_by(data, 200601179))
    assert not _is_error(result), result
    assert "warning" not in result
    await _opened(before, tmp_path / "early.3dm")
    await reset_document()  # release the file


async def test_open_still_reads_files_from_older_rhinos(fresh_document, tmp_path):
    current = int((await _saved_boxes(tmp_path))[24:32]) // 10
    versions = range(2, current + 1)
    await _script(
        f"""
import Rhino
for version in {list(versions)}:
    options = Rhino.FileIO.FileWriteOptions()
    options.FileVersion = version
    options.UpdateDocumentPath = False
    options.SuppressDialogBoxes = True
    assert Rhino.RhinoDoc.ActiveDoc.WriteFile("{tmp_path.as_posix()}/v%d.3dm" % version, options)
"""
    )

    for version in versions:
        path = tmp_path / f"v{version}.3dm"
        written = int(path.read_bytes()[24:32])
        assert written in (version, version * 10)
        before = await _document()
        result = await _tool("rhino_document_ops", {"action": "open", "path": str(path)})
        assert not _is_error(result), result
        assert result["objectCount"] == 2
        assert "warning" not in result
        await _opened(before, path)
        if version >= 5:
            data = path.read_bytes()
            cut = await _open_bytes(tmp_path / "cut.3dm", data[: _table(data, GEOMETRY)[1]])
            _failure(cut, "file_damaged")
    await reset_document()  # release the file


@pytest.mark.parametrize("action", ["save", "save_copy"])
async def test_save_into_a_missing_folder_is_refused(fresh_document, tmp_path, action):
    await _boxes()
    before = await _document()
    path = tmp_path / "missing" / "a.3dm"

    result = await _tool("rhino_document_ops", {"action": action, "path": str(path)})

    data = _failure(result, "folder_not_found")
    assert Path(data["folder"]) == path.parent
    assert not path.parent.exists()
    assert await _document() == before


@pytest.mark.parametrize("action", ["save", "save_copy"])
async def test_save_below_a_file_is_refused(fresh_document, tmp_path, action):
    await _boxes()
    parent = tmp_path / "file.txt"
    parent.write_bytes(b"keep")

    result = await _tool("rhino_document_ops", {"action": action, "path": str(parent / "a.3dm")})

    _failure(result, "not_a_folder")
    assert parent.read_bytes() == b"keep"


@pytest.mark.parametrize("action", ["save", "save_copy"])
async def test_save_over_a_read_only_file_is_refused(fresh_document, tmp_path, action):
    await _boxes()
    path = tmp_path / "locked.3dm"
    path.write_bytes(b"keep")
    path.chmod(0o444)
    try:
        result = await _tool("rhino_document_ops", {"action": action, "path": str(path)})

        data = _failure(result, "save_failed")
        assert "read-only" in data["next_action"]
        assert path.read_bytes() == b"keep"
    finally:
        path.chmod(0o666)


@pytest.mark.parametrize("action", ["save", "save_copy"])
async def test_save_over_a_file_in_use_gives_rhinos_reason(fresh_document, tmp_path, action):
    import ctypes

    await _boxes()
    path = tmp_path / "in use.3dm"
    path.write_bytes(b"keep")
    kernel32 = ctypes.windll.kernel32
    kernel32.CreateFileW.restype = ctypes.c_void_p
    # Open for reading, shared with nobody.
    handle = kernel32.CreateFileW(str(path), 0x80000000, 0, None, 3, 0, None)
    assert handle != ctypes.c_void_p(-1).value
    try:
        result = await _tool("rhino_document_ops", {"action": action, "path": str(path)})
    finally:
        kernel32.CloseHandle(ctypes.c_void_p(handle))

    data = _failure(result, "save_failed")
    assert data["reasonCode"] != 0
    assert "Rhino's reason: " in data["error"]
    assert path.read_bytes() == b"keep"


async def test_save_still_retargets_the_document(fresh_document, tmp_path):
    await _boxes()
    path = tmp_path / "a.3dm"

    result = await _tool("rhino_document_ops", {"action": "save", "path": str(path)})

    assert not _is_error(result), result
    assert path.stat().st_size > 0
    after = await _document()
    assert os.path.normcase(after["path"]) == os.path.normcase(str(path))
    assert after["modified"] is False
    await reset_document()  # release the file
