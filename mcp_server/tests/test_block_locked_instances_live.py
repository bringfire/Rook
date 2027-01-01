"""Live checks that no block route leaves an object next to its replacement.

Rhino does not delete a locked, hidden or locked-layer object on a plain
request. Every test compares all objects of the document, hidden ones included,
before and after the call.
"""

from __future__ import annotations

import json

import pytest

from rook.server import _mcp_tool_executor

from .conftest import _is_error

pytestmark = [pytest.mark.requires_rhino, pytest.mark.asyncio]

# Rhino deletes an object on a layer that is only turned off.
EDITABLE = ["normal", "hidden-layer"]
KEPT = {"locked": "locked", "locked-layer": "locked", "hidden": "hidden"}
STATES = [*EDITABLE, *KEPT]

_SETUP = """
import json, System, Rhino, Rhino.Geometry as rg
doc = Rhino.RhinoDoc.ActiveDoc
O, X = rg.Point3d.Origin, rg.Transform
def cube(x):
    return rg.Box(rg.Plane.WorldXY, rg.Interval(x, x + 1), rg.Interval(0, 1), rg.Interval(0, 1)).ToBrep()
def define(name, x):
    doc.InstanceDefinitions.Add(name, "", O, [cube(x)], [Rhino.DocObjects.ObjectAttributes()])
def on_layer():
    layer = doc.Layers.FindName("Kept")
    index = layer.Index if layer else doc.Layers.Add("Kept", System.Drawing.Color.Black)
    attributes = Rhino.DocObjects.ObjectAttributes()
    attributes.LayerIndex = index
    attributes.Name = "mine"
    return attributes
def instance(name, y):
    return doc.Objects.AddInstanceObject(doc.InstanceDefinitions.Find(name).Index, X.Translation(0, y, 0), on_layer())
def put(state, made):
    if state == "locked": doc.Objects.Lock(made, True)
    if state == "hidden": doc.Objects.Hide(made, True)
    layer = doc.Layers.FindName("Kept")
    if state == "locked-layer": layer.IsLocked = True
    if state == "hidden-layer": layer.IsVisible = False
    if state == "locked-parent-layer":
        parent = doc.Layers.Add("Parent", System.Drawing.Color.Black)
        layer.ParentLayerId = doc.Layers[parent].Id
        doc.Layers[parent].IsLocked = True
"""

_MODEL = """
import json, Rhino
doc = Rhino.RhinoDoc.ActiveDoc
settings = Rhino.DocObjects.ObjectEnumeratorSettings()
settings.HiddenObjects = settings.LockedObjects = settings.NormalObjects = True
found = []
for o in doc.Objects.GetObjectList(settings):
    box = o.Geometry.GetBoundingBox(True)
    block = o.InstanceDefinition.Name if isinstance(o, Rhino.DocObjects.InstanceObject) else None
    found.append([block, [round(v, 4) + 0.0 for v in (*box.Min, *box.Max)], o.Attributes.Name or "",
                  doc.Layers[o.Attributes.LayerIndex].Name, str(o.Attributes.Mode)])
print(json.dumps(sorted(found, key=str)))
"""


async def _run(code: str) -> str:
    res = await _mcp_tool_executor("rhino_execute", {"code": code})
    assert not _is_error(res), res
    return str(res["output"]).strip()


async def _model() -> list:
    return json.loads((await _run(_MODEL)).splitlines()[-1])


async def _instances(state: str, count: int = 1) -> list[str]:
    """Blocks A and B, and ``count`` instances of A of which the first is in ``state``."""
    return json.loads((await _run(_SETUP + f"""
define("A", 0); define("B", 5)
made = [instance("A", 50 * i) for i in range({count})]
if "{state}".endswith("layer"):
    for i, other in enumerate(made[1:]):
        doc.Objects.ModifyAttributes(other, Rhino.DocObjects.ObjectAttributes(), True)
put("{state}", made[0])
print(json.dumps([str(m) for m in made]))
""")).splitlines()[-1])


# What each route makes of the instance of A at the origin.
ROUTES = {
    "rhino_block_transform_instance": (
        {"move": [0, 0, 7]}, ["A", [0, 0, 7, 1, 1, 8], "mine", "Kept", "Normal"]),
    "rhino_block_replace_instance": (
        {"newBlockName": "B"}, ["B", [5, 0, 0, 6, 1, 1], "mine", "Kept", "Normal"]),
    "rhino_block_explode": ({}, [None, [0, 0, 0, 1, 1, 1], "", None, "Normal"]),
}


@pytest.mark.parametrize("state", EDITABLE)
@pytest.mark.parametrize("route", ROUTES)
async def test_an_instance_that_can_be_changed_is_changed(fresh_document, route, state):
    args, expected = ROUTES[route]
    [made] = await _instances(state)
    res = await _mcp_tool_executor(route, {"id": made, **args})
    assert not _is_error(res), res
    [after] = await _model()
    if expected[3] is None:
        after[3] = None
    assert after == expected


@pytest.mark.parametrize("state", KEPT)
@pytest.mark.parametrize("route", ROUTES)
async def test_an_instance_rhino_will_not_delete_is_refused_and_nothing_changes(fresh_document, route, state):
    [made] = await _instances(state)
    before = await _model()
    res = await _mcp_tool_executor(route, {"id": made, **ROUTES[route][0]})
    assert await _model() == before
    assert _is_error(res), res
    assert KEPT[state] in str(res) and "left as it is" in str(res), res


@pytest.mark.parametrize("state", STATES)
async def test_a_batch_leaves_such_an_item_and_does_the_others(fresh_document, state):
    made = await _instances(state, count=3)
    before = await _model()
    res = await _mcp_tool_executor("rhino_block_replace_instance_batch", {
        "items": [{"id": i, "newBlockName": "B"} for i in made]})
    assert not _is_error(res), res
    after = await _model()
    assert len(after) == 3
    if state in EDITABLE:
        assert (res["routed"], res["skipped"], res["errors"]) == (3, 0, [])
        assert [o[0] for o in after] == ["B"] * 3
        return
    assert (res["routed"], res["skipped"]) == (2, 1)
    [error] = res["errors"]
    assert (error["id"], error["error"]) == (made[0], KEPT[state])
    assert "left as it is" in error["message"]
    assert sorted(o[0] for o in after) == ["A", "B", "B"]
    [kept] = [o for o in after if o[0] == "A"]
    assert kept in before


@pytest.mark.parametrize("state", STATES)
async def test_a_merge_replaces_every_instance_and_keeps_its_state(fresh_document, state):
    await _instances(state, count=2)
    before = await _model()
    res = await _mcp_tool_executor("rhino_block_merge", {"target": "B", "sources": ["A"], "dryRun": False})
    assert not _is_error(res), res
    assert res["sources"][0]["purgeable"] is True, res
    after = await _model()
    # Block B is block A moved by 5 along x.
    expected = [["B", [b[0] + 5, *b[1:3], b[3] + 5, *b[4:]], *rest] for _, b, *rest in before]
    assert sorted(after, key=str) == sorted(expected, key=str)


async def test_a_merge_leaves_instances_of_a_reference_file_alone(fresh_document, tmp_path):
    path = str(tmp_path / "reference.3dm")
    await _run(_SETUP + f"""
source = Rhino.FileIO.File3dm()
index = source.AllInstanceDefinitions.Add("A", "", O, [cube(0)], [Rhino.DocObjects.ObjectAttributes()])
source.Objects.AddInstanceObject(index, X.Identity)
assert source.Write({path!r}, 8)
define("B", 5)
assert Rhino.RhinoApp.RunScript('_-Worksession _Attach "' + {path!r} + '" _Enter', False)
""")
    name = json.loads((await _run("""
import json, Rhino
print(json.dumps([d.Name for d in Rhino.RhinoDoc.ActiveDoc.InstanceDefinitions if d and len(d.GetReferences(0)) and d.GetReferences(0)[0].IsReference]))
""")).splitlines()[-1])
    assert len(name) == 1, "the reference file was not attached"
    count = "import Rhino\nprint(len([o for d in Rhino.RhinoDoc.ActiveDoc.InstanceDefinitions if d for o in d.GetReferences(0)]))"
    before = await _run(count)
    try:
        for dry_run in (True, False):
            res = await _mcp_tool_executor("rhino_block_merge", {"target": "B", "sources": name, "dryRun": dry_run})
            assert _is_error(res), res
            assert "reference file" in str(res), res
            assert await _run(count) == before
    finally:
        await _run(f"""
import Rhino
Rhino.RhinoApp.RunScript('_-Worksession _Detach "' + {path!r} + '" _Enter', False)
""")


# Every route that builds a definition from model objects. The base point is off
# the origin, so the route works through temporary copies.
BUILDS = {
    "rhino_block_create": ("replaceWithInstance", {"name": "NEW", "basePoint": [20, 0, 0]}),
    "rhino_block_add_objects": ("deleteOriginals", {"name": "OLD"}),
    "rhino_block_replace_geometry": ("deleteOriginals", {"name": "OLD"}),
}


async def _seed_block() -> None:
    """Block OLD, one cube, with its base point off the origin and no instance."""
    seed = json.loads((await _run(_SETUP + """
print(json.dumps(str(doc.Objects.AddBrep(cube(20)))))
""")).splitlines()[-1])
    res = await _mcp_tool_executor("rhino_block_create", {
        "name": "OLD", "ids": [seed], "basePoint": [20, 0, 0], "replaceWithInstance": False})
    assert not _is_error(res), res
    await _run(_SETUP + f"doc.Objects.Delete(System.Guid({seed!r}), True)")


async def _original(state: str, x: int = 30) -> str:
    return json.loads((await _run(_SETUP + f"""
made = doc.Objects.AddBrep(cube({x}), on_layer())
put("{state}", made)
print(json.dumps(str(made)))
""")).splitlines()[-1])


async def _definitions() -> list:
    return json.loads((await _run("""
import json, Rhino
print(json.dumps(sorted([d.Name, sorted(str(o.Id) for o in d.GetObjects())]
    for d in Rhino.RhinoDoc.ActiveDoc.InstanceDefinitions if d and not d.IsDeleted)))
""")).splitlines()[-1])


@pytest.mark.parametrize("state,delete", [
    *((state, False) for state in STATES), *((state, True) for state in EDITABLE)])
@pytest.mark.parametrize("route", BUILDS)
async def test_no_temporary_copy_stays_behind(fresh_document, route, state, delete):
    option, args = BUILDS[route]
    await _seed_block()
    source = await _original(state)
    before = await _model()
    assert len(before) == 1

    res = await _mcp_tool_executor(route, {**args, "ids": [source], option: delete})
    assert not _is_error(res), res
    after = await _model()

    if route != "rhino_block_create":
        assert res["originalsDeleted"] is delete, res
    elif delete:
        assert res["originalsDeleted"] is True, res
        [placed] = [o for o in after if o[0] == "NEW"]
        assert placed[1] == before[0][1]
        after.remove(placed)
    assert after == ([] if delete else before)


REFUSED = {**KEPT, "locked-parent-layer": "locked"}


@pytest.mark.parametrize("chosen", [(), (True,)], ids=["default", "asked"])
@pytest.mark.parametrize("state", REFUSED)
@pytest.mark.parametrize("route", BUILDS)
async def test_an_original_that_would_stay_is_refused_and_nothing_changes(fresh_document, route, state, chosen):
    option, args = BUILDS[route]
    await _seed_block()
    source = await _original(state)
    before, definitions = await _model(), await _definitions()

    res = await _mcp_tool_executor(route, {**args, "ids": [source], **{option: True for _ in chosen}})

    assert await _model() == before
    assert await _definitions() == definitions
    assert _is_error(res), res
    assert source in str(res) and REFUSED[state] in str(res), res
    # The way out that needs no change to the object.
    assert f"{option}=false" in str(res) and "Nothing was changed" in str(res), res


@pytest.mark.parametrize("route", BUILDS)
async def test_every_original_that_would_stay_is_named(fresh_document, route):
    _, args = BUILDS[route]
    await _seed_block()
    fine, locked, hidden = [await _original(state, x) for state, x in (("normal", 30), ("locked", 40), ("hidden", 50))]
    before, definitions = await _model(), await _definitions()

    if "basePoint" in args:
        # At the origin Rhino gets the originals themselves and not copies of them.
        args = {**args, "basePoint": [0, 0, 0]}
    res = await _mcp_tool_executor(route, {**args, "ids": [fine, locked, hidden]})

    assert await _model() == before
    assert await _definitions() == definitions
    assert _is_error(res), res
    assert locked in str(res) and hidden in str(res) and fine not in str(res), res


@pytest.mark.parametrize("route", BUILDS)
async def test_an_original_in_a_reference_file_is_refused(fresh_document, tmp_path, route):
    option, args = BUILDS[route]
    await _seed_block()
    path = str(tmp_path / "reference.3dm")
    source = json.loads((await _run(_SETUP + f"""
source = Rhino.FileIO.File3dm()
made = source.Objects.AddBrep(cube(30))
assert source.Write({path!r}, 8)
assert Rhino.RhinoApp.RunScript('_-Worksession _Attach "' + {path!r} + '" _Enter', False)
settings = Rhino.DocObjects.ObjectEnumeratorSettings()
settings.ReferenceObjects = True
print(json.dumps([str(o.Id) for o in doc.Objects.GetObjectList(settings) if o.IsReference]))
""")).splitlines()[-1])
    try:
        assert len(source) == 1, "the reference file was not attached"
        definitions = await _definitions()
        res = await _mcp_tool_executor(route, {**args, "ids": source})
        assert await _definitions() == definitions
        assert _is_error(res), res
        assert source[0] in str(res) and "reference file" in str(res), res
    finally:
        await _run(f"""
import Rhino
Rhino.RhinoApp.RunScript('_-Worksession _Detach "' + {path!r} + '" _Enter', False)
""")
