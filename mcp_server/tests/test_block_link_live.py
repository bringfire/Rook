"""Live check of where rhino_block_link puts a block, before and after a refresh."""

from __future__ import annotations

import json
import os

import pytest

from rook.server import _mcp_tool_executor

from .conftest import _is_error

pytestmark = [pytest.mark.requires_rhino, pytest.mark.asyncio]


async def _instance_box(name: str) -> list[float]:
    res = await _mcp_tool_executor("rhino_execute", {"code": f"""
import json, Rhino
doc = Rhino.RhinoDoc.ActiveDoc
box = Rhino.Geometry.BoundingBox.Empty
for o in doc.InstanceDefinitions.Find({name!r}).GetReferences(0):
    for m in o.InstanceDefinition.GetObjects():
        shape = m.Geometry.Duplicate()
        shape.Transform(o.InstanceXform)
        box.Union(shape.GetBoundingBox(True))
print(json.dumps([round(v, 4) + 0.0 for v in (*box.Min, *box.Max)]))
"""})
    assert not _is_error(res), res
    return json.loads(str(res["output"]).strip().splitlines()[-1])


@pytest.mark.parametrize("update_type", ["static", "linked", "linkedAndEmbedded"])
async def test_a_linked_block_lands_on_its_insertion_point(fresh_document, tmp_path, update_type):
    path = str(tmp_path / "source.3dm")
    res = await _mcp_tool_executor("rhino_execute", {"code": f"""
import Rhino, Rhino.Geometry as rg
source = Rhino.FileIO.File3dm()
source.Settings.ModelUnitSystem = Rhino.RhinoDoc.ActiveDoc.ModelUnitSystem
source.Objects.AddBrep(rg.Box(rg.Plane.WorldXY, rg.Interval(10, 12), rg.Interval(4, 5), rg.Interval(0, 1)).ToBrep())
assert source.Write({path!r}, 8)
"""})
    assert not _is_error(res) and os.path.exists(path), res

    res = await _mcp_tool_executor("rhino_block_link", {
        "path": path, "name": "LINKED", "updateType": update_type, "insertionPoint": [100, 0, 0]})
    assert not _is_error(res), res
    assert await _instance_box("LINKED") == [100, 0, 0, 102, 1, 1]

    if update_type != "static":
        res = await _mcp_tool_executor("rhino_block_refresh", {"name": "LINKED"})
        assert not _is_error(res), res
        assert await _instance_box("LINKED") == [100, 0, 0, 102, 1, 1]
