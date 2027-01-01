"""Live checks that a purge only removes blocks nothing in the document shows.

Rhino deletes a definition that another definition contains without a word, and
keeps blocks of linked and worksession files although it was asked to delete
them. So every test compares the answer with the block table before and after.
"""

from __future__ import annotations

import json

import pytest

from rook.server import _mcp_tool_executor

from .conftest import _is_error

pytestmark = [pytest.mark.requires_rhino, pytest.mark.asyncio]

_SETUP = """
import json, System, Rhino, Rhino.Geometry as rg
doc = Rhino.RhinoDoc.ActiveDoc
blocks = doc.InstanceDefinitions
def define(name, *nested):
    geometry = [rg.Sphere(rg.Point3d.Origin, 1).ToBrep()]
    for inner in nested:
        geometry.append(rg.InstanceReferenceGeometry(blocks.Find(inner).Id, rg.Transform.Translation(5, 0, 0)))
    attributes = [Rhino.DocObjects.ObjectAttributes() for _ in geometry]
    assert blocks.Add(name, "", rg.Point3d.Origin, geometry, attributes) >= 0
def place(name, attributes=None):
    return doc.Objects.AddInstanceObject(
        blocks.Find(name).Index, rg.Transform.Identity, attributes or Rhino.DocObjects.ObjectAttributes())
def delete(name):
    assert blocks.Delete(blocks.Find(name).Index, False, True)
"""


async def _run(code: str) -> str:
    res = await _mcp_tool_executor("rhino_execute", {"code": _SETUP + code})
    assert not _is_error(res), res
    return str(res["output"]).strip()


async def _blocks() -> list[str]:
    return json.loads((await _run(
        "print(json.dumps(sorted(b.Name for b in blocks if b is not None and not b.IsDeleted)))"
    )).splitlines()[-1])


async def _purge(**arguments) -> list[str]:
    """Purges, and checks the whole answer against the block table."""
    before = await _blocks()
    res = await _mcp_tool_executor("rhino_block_purge", arguments)
    assert not _is_error(res), res
    after = await _blocks()
    assert sorted(res["purgedNames"]) == sorted(set(before) - set(after))
    assert res["purgedCount"] == len(before) - len(after)
    assert res["remainingCount"] == len(after)
    return after


async def _merge(target: str, *sources: str, dry_run: bool) -> dict[str, bool]:
    res = await _mcp_tool_executor(
        "rhino_block_merge", {"target": target, "sources": list(sources), "dryRun": dry_run})
    assert not _is_error(res), res
    return {s["name"]: s["purgeable"] for s in res["sources"]}


@pytest.mark.parametrize("state", ["normal", "hidden", "locked", "layout"])
async def test_a_block_used_inside_a_placed_block_is_kept(fresh_document, state):
    await _run(f"""
define("Inner"); define("Middle", "Inner"); define("Outer", "Middle"); define("Free")
attributes = Rhino.DocObjects.ObjectAttributes()
if "{state}" == "layout":
    page = doc.Views.AddPageView("Sheet", 100, 100)
    attributes.Space = Rhino.DocObjects.ActiveSpace.PageSpace
    attributes.ViewportId = page.MainViewport.Id
made = place("Outer", attributes)
if "{state}" == "hidden": doc.Objects.Hide(made, True)
if "{state}" == "locked": doc.Objects.Lock(made, True)
""")
    assert await _purge() == ["Inner", "Middle", "Outer"]


async def test_a_kept_block_has_its_name_in_the_saved_file(fresh_document, tmp_path):
    path = tmp_path / "kept.3dm"
    await _run('define("Inner"); define("Outer", "Inner"); place("Outer")')
    await _purge()
    names = await _run(f"""
assert doc.WriteFile({str(path)!r}, Rhino.FileIO.FileWriteOptions())
saved = Rhino.FileIO.File3dm.Read({str(path)!r})
print(json.dumps(sorted(b.Name for b in saved.AllInstanceDefinitions)))
""")
    assert json.loads(names.splitlines()[-1]) == ["Inner", "Outer"]


async def test_a_whole_unused_chain_goes_in_one_purge_and_one_undo_brings_it_back(fresh_document):
    await _run('define("Inner"); define("Middle", "Inner"); define("Outer", "Middle")')
    assert await _purge() == []
    res = await _mcp_tool_executor("rhino_document_ops", {"action": "undo"})
    assert not _is_error(res), res
    assert await _blocks() == ["Inner", "Middle", "Outer"]


async def test_what_an_unused_and_a_placed_block_share_is_kept(fresh_document):
    await _run('define("Shared"); define("Unused", "Shared"); define("Placed", "Shared"); place("Placed")')
    assert await _purge() == ["Placed", "Shared"]


async def test_a_deleted_block_or_instance_keeps_nothing(fresh_document):
    """Rhino remembers both for undo. They must not count as a use."""
    await _run("""
define("WasInside"); define("Container", "WasInside"); delete("Container")
define("WasPlaced"); doc.Objects.Delete(place("WasPlaced"), True)
""")
    assert await _purge() == []


async def test_nothing_is_purged_when_unused_is_off(fresh_document):
    await _run('define("Free")')
    assert await _purge(unused=False) == ["Free"]


@pytest.mark.parametrize("update_type", ["linked", "linkedAndEmbedded", "static"])
async def test_the_blocks_inside_a_linked_file_stay_and_go_with_it(fresh_document, tmp_path, update_type):
    path = tmp_path / "source.3dm"
    await _run(f"""
define("Sub"); define("Mid", "Sub"); place("Mid")
assert doc.WriteFile({str(path)!r}, Rhino.FileIO.FileWriteOptions())
for made in list(doc.Objects): doc.Objects.Delete(made, True)
delete("Mid"); delete("Sub")
""")
    res = await _mcp_tool_executor(
        "rhino_block_link", {"name": "Link", "path": str(path), "updateType": update_type})
    assert not _is_error(res), res
    linked = await _blocks()
    assert len(linked) == 3
    await _run('place("Link")')
    assert await _purge() == linked
    await _run("for made in list(doc.Objects): doc.Objects.Delete(made, True)")
    left = await _purge()
    if update_type == "linked" and await _run("print(Rhino.RhinoApp.ExeVersion)") == "8":
        # Rhino 8 takes only the first level along with the linked block. It
        # refuses to delete the next one, even when forced, and does not save it.
        assert left == [name for name in linked if name.endswith("Sub")]
    else:
        assert left == []


async def test_blocks_of_a_worksession_file_are_not_reported_as_purged(fresh_document, tmp_path):
    path = tmp_path / "attached.3dm"
    await _run(f"""
define("Spare"); assert doc.WriteFile({str(path)!r}, Rhino.FileIO.FileWriteOptions()); delete("Spare")
define("Free"); define("Target")
assert Rhino.RhinoApp.RunScript('_-Worksession _Attach "{path.as_posix()}" _Enter', False)
""")
    [spare] = [b for b in await _blocks() if "Spare" in b and b != "Spare"]
    assert await _merge("Target", spare, dry_run=True) == {spare: False}
    assert await _purge() == [spare]


# What is placed, the merge, and which of its sources a purge can remove then.
MERGES = {
    "plain": (["Source"], ("Target", "Source"), {"Source": True}),
    "not placed at all": ([], ("Target", "Source"), {"Source": True}),
    "inside a placed block": (["Source", "Outer"], ("Target", "Source"), {"Source": False}),
    "deep inside a placed block": (["Source", "Outermost"], ("Target", "Source"), {"Source": False}),
    "inside an unused block": (["Source"], ("Target", "Source"), {"Source": True}),
    "inside the target that gets its instances": (["Source"], ("Outer", "Source"), {"Source": False}),
    "inside the target that gets none": ([], ("Outer", "Source"), {"Source": True}),
    "inside another source": (["Source", "Outer"], ("Target", "Source", "Outer"), {"Source": True, "Outer": True}),
    "inside a source that is itself inside a placed block": (
        ["Outermost"], ("Target", "Source", "Outer"), {"Source": False, "Outer": False}),
}


@pytest.mark.parametrize("case", MERGES)
async def test_a_merge_says_what_a_purge_will_then_do(fresh_document, case):
    placed, names, expected = MERGES[case]
    await _run(f"""
define("Target"); define("Source"); define("Outer", "Source"); define("Outermost", "Outer")
for name in {placed!r}: place(name)
""")
    assert await _merge(*names, dry_run=True) == expected
    assert await _merge(*names, dry_run=False) == expected
    left = await _purge()
    assert {name: name not in left for name in expected} == expected


@pytest.mark.parametrize("state", ["Hide", "Lock"])
async def test_a_merged_source_can_be_purged_when_its_instance_is_hidden_or_locked(fresh_document, state):
    await _run(f'define("Target"); define("Source"); doc.Objects.{state}(place("Source"), True)')
    assert await _merge("Target", "Source", dry_run=True) == {"Source": True}
    assert await _merge("Target", "Source", dry_run=False) == {"Source": True}
    assert await _purge() == ["Target"]


@pytest.mark.parametrize("dry_run", [True, False])
async def test_a_block_is_the_same_source_in_any_letter_case(fresh_document, dry_run):
    await _run('define("Chair"); define("Stool"); place("Chair"); place("Stool")')
    res = await _mcp_tool_executor("rhino_block_merge", {
        "target": "Chair", "sources": ["chair", "Stool", "STOOL"], "dryRun": dry_run})
    assert not _is_error(res), res
    assert [(s["name"], s["instanceCount"]) for s in res["sources"]] == [("Stool", 1)]
    assert res["errors"] == [{"name": "chair", "error": "target_in_sources"}]


async def test_a_merge_into_itself_in_another_letter_case_is_refused(fresh_document):
    await _run('define("Chair"); place("Chair")')
    ids = "print(sorted(str(o.Id) for o in doc.Objects))"
    before = await _run(ids)
    res = await _mcp_tool_executor(
        "rhino_block_merge", {"target": "Chair", "sources": ["chair"], "dryRun": False})
    assert _is_error(res), res
    assert await _run(ids) == before
