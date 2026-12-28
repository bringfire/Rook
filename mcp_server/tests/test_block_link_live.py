"""Live check of where rhino_block_link puts a block, before and after a refresh."""

from __future__ import annotations

import json
import os

import pytest

from rook.server import _mcp_tool_executor

from .conftest import _is_error

pytestmark = [pytest.mark.requires_rhino, pytest.mark.asyncio]


# What is in each file besides the box from (10, 4, 0) to (12, 5, 1), and where
# the block has to be once its minimum corner is at (100, 0, 0). The document is
# in millimeters.
FILES = {
    "plain": ("", [100, 0, 0, 102, 1, 1]),
    "base_point": ("source.Settings.ModelBasepoint = rg.Point3d(4, 1, 0)", [100, 0, 0, 102, 1, 1]),
    "inches": ("source.Settings.ModelUnitSystem = Rhino.UnitSystem.Inches", [100, 0, 0, 150.8, 25.4, 25.4]),
    "point_cloud": (
        "source.Objects.AddPointCloud([rg.Point3d(0, 0, 0), rg.Point3d(1, 1, 0)])",
        [100, 0, 0, 112, 5, 1]),
    "nested_block": ("""
inner = source.AllInstanceDefinitions.Add("INNER", "", rg.Point3d.Origin, [rg.LineCurve(rg.Point3d(0, 0, 0), rg.Point3d(1, 1, 1))], [Rhino.DocObjects.ObjectAttributes()])
source.Objects.AddInstanceObject(inner, rg.Transform.Translation(20, 0, 0))
""", [100, 0, 0, 111, 5, 1]),
}


async def _run(code: str) -> str:
    res = await _mcp_tool_executor("rhino_execute", {"code": code})
    assert not _is_error(res), res
    return str(res["output"]).strip()


async def _write_file(path: str, extra: str, box: bool = True) -> None:
    await _run(f"""
import Rhino, Rhino.Geometry as rg
doc = Rhino.RhinoDoc.ActiveDoc
doc.AdjustModelUnitSystem(Rhino.UnitSystem.Millimeters, False)
source = Rhino.FileIO.File3dm()
source.Settings.ModelUnitSystem = Rhino.UnitSystem.Millimeters
if {box}:
    source.Objects.AddBrep(rg.Box(rg.Plane.WorldXY, rg.Interval(10, 12), rg.Interval(4, 5), rg.Interval(0, 1)).ToBrep())
{extra}
assert source.Write({path!r}, 8)
""")
    assert os.path.exists(path)


async def _instance_box(name: str) -> list[float]:
    return json.loads((await _run(f"""
import json, Rhino
doc = Rhino.RhinoDoc.ActiveDoc
box = Rhino.Geometry.BoundingBox.Empty
def add(instance, outer):
    xform = outer * instance.InstanceXform
    for m in instance.InstanceDefinition.GetObjects():
        if isinstance(m, Rhino.DocObjects.InstanceObject):
            add(m, xform)
        else:
            shape = m.Geometry.Duplicate()
            shape.Transform(xform)
            box.Union(shape.GetBoundingBox(True))
for o in doc.InstanceDefinitions.Find({name!r}).GetReferences(0):
    add(o, Rhino.Geometry.Transform.Identity)
print(json.dumps([round(v, 4) + 0.0 for v in (*box.Min, *box.Max)]))
""")).splitlines()[-1])


async def _content() -> str:
    return await _run("""
import Rhino
doc = Rhino.RhinoDoc.ActiveDoc
print(sorted(str(o.Id) for o in doc.Objects), sorted(d.Name for d in doc.InstanceDefinitions.GetList(True) if not d.IsReference))
""")


@pytest.mark.parametrize("update_type", ["static", "linked", "linkedAndEmbedded"])
@pytest.mark.parametrize("kind", FILES)
async def test_a_linked_block_lands_on_its_insertion_point(fresh_document, tmp_path, kind, update_type):
    extra, expected = FILES[kind]
    path = str(tmp_path / "source.3dm")
    await _write_file(path, extra)

    res = await _mcp_tool_executor("rhino_block_link", {
        "path": path, "name": "LINKED", "updateType": update_type, "insertionPoint": [100, 0, 0]})
    assert not _is_error(res), res
    assert await _instance_box("LINKED") == expected

    if update_type != "static":
        res = await _mcp_tool_executor("rhino_block_refresh", {"name": "LINKED"})
        assert not _is_error(res), res
        assert await _instance_box("LINKED") == expected


@pytest.mark.parametrize("kind", ["empty", "damaged"])
async def test_a_link_that_fails_adds_nothing(fresh_document, tmp_path, kind):
    path = str(tmp_path / "source.3dm")
    await _write_file(path, "", box=False)
    if kind == "damaged":
        with open(path, "wb") as handle:
            handle.write(b"not a Rhino file")

    before = await _content()
    res = await _mcp_tool_executor("rhino_block_link", {
        "path": path, "name": "LINKED", "insertionPoint": [100, 0, 0]})
    assert _is_error(res), res
    assert await _content() == before
