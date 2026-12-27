"""The packaged `gh` skill: build Grasshopper definitions from a short text program."""

from __future__ import annotations

import asyncio
import importlib.util
import json
import re
import sys
import tomllib
import types
from pathlib import Path

import pytest

from tests.fake_grasshopper import Canvas, Document, Goo, Obj, wire

ROOT = Path(__file__).resolve().parents[2]
SKILL_ROOT = ROOT / "installer" / "agent-assets" / "prime-skills" / "gh"


COMPONENTS = {
    "Series": ("Sets", "SNC", ["S"]),
    "Addition": ("Maths", "AB", ["R"]),
    "LargerThan": ("Maths", "AB", [">", ">="]),
    "ConstructPoint": ("Vector", "XYZ", ["Pt"]),
}


class FakeRook:
    """Rook in front of a stand-in canvas. Scripts for Rhino really run; `edit_fault` spoils the next gh_edit."""

    def __init__(self, *own_work, locked=True):
        self.canvas, self.locked = Canvas(Document()), locked
        self.edits, self.scripts, self.edit_fault, self.before_edit = [], [], None, None
        for obj in own_work:
            self.canvas.document.add(obj)

    @property
    def doc(self):
        return self.canvas.document

    async def __call__(self, name, args):
        """Answer as Prime passes it on: the data of a success, or an exception holding Rook's error text."""
        r = await self._answer(name, args)
        if r["success"]:
            return r["data"]
        raise RuntimeError("Error: " + json.dumps(r.get("data") or {"error": r["error"]}, indent=2))

    async def _answer(self, name, args):
        if name == "gh_snapshot":
            if self.edit_fault == "snapshot":
                self.edit_fault = None
                return {"success": False, "error": "timed out"}
            locked = {"ghDocumentId": self.doc.DocumentID} if self.locked else {}
            return {"success": True, "data": {"epoch": 1, **locked}}
        if name == "gh_edit":
            if self.locked and "expectedGhDocumentId" not in args:
                return {"success": False, "error": "gh_target_required"}
            if self.before_edit:
                self.before_edit()
            if self.locked and args["expectedGhDocumentId"] != self.doc.DocumentID:
                return {"success": False, "data": {"error": "gh_target_changed"}}
            return self._edit(args)
        if name == "gh_status":
            return {"success": True, "data": {"document_id": self.doc.DocumentID}}
        assert name == "rhino_execute"
        code = args["code"]
        if "ObjectProxies" in code:
            out = [{"name": n, "category": c, "subCategory": "", "guid": n, "description": n} for n, (c, _, _) in COMPONENTS.items()]
        elif "EmitObject" in code:
            port = lambda n: {"name": n, "nickName": n, "typeName": "Number", "access": "item", "optional": False, "default": None}
            out = {n: {"i": [port(x) for x in i], "o": [port(x) for x in o]} for n, (_, i, o) in COMPONENTS.items()}
        else:
            self.scripts.append(code)
            return {"success": True, "data": {"output": self.canvas.run(code)}}
        return {"success": True, "data": {"output": "GHJSON" + json.dumps(out)}}

    def _edit(self, args):
        self.edits.append(args)
        made, errors, connected = {}, [], 0
        create = args["create"][:-1] if self.edit_fault == "component" else args["create"]
        for c in create:
            y = c["pos"][1]
            if "guid" in c:
                _, inputs, outputs = COMPONENTS[c["guid"]]
                values = {">": [Goo("GH_Boolean", False)], ">=": [Goo("GH_Boolean", True)]}
                obj = Obj("component", c["guid"], y, inputs, [(o, values.get(o, [Goo("GH_Number", 1.0)])) for o in outputs])
            else:
                obj = Obj(c["type"], c.get("nick", ""), y, value=c.get("value"))
            made[c["temp_id"]] = self.doc.add(obj)
        if len(create) < len(args["create"]):
            errors.append("Create failed: T9 refused")
        for n, flow in enumerate(args["connect"]):
            a, i, b, j = re.fullmatch(r"(T\d+)\.O(\d+)>(T\d+)\.I(\d+)", flow).groups()
            if a not in made or b not in made or (self.edit_fault == "wire" and n == 0):
                errors.append(f"connect: {flow} refused")
                continue
            wire(made[a], int(i), made[b], int(j))
            connected += 1
        summary = {"instance_guids": {t: o.InstanceGuid for t, o in made.items()}, "connected": connected, "errors": errors or None}
        self.edit_fault = None
        return {"success": not errors, "data": {"edit_summary": summary}}


@pytest.fixture
def gh(monkeypatch):
    monkeypatch.setattr(sys, "dont_write_bytecode", True)  # the source folder is what gets packaged
    spec = importlib.util.spec_from_file_location(
        "packaged_gh", SKILL_ROOT / "src/gh/__init__.py", submodule_search_locations=[]
    )
    module = importlib.util.module_from_spec(spec)
    monkeypatch.setitem(sys.modules, "packaged_gh", module)
    spec.loader.exec_module(module)
    return module


def _build(gh, rook, program="count = Slider(5, 1, 9)\ni = Series(0, 1, count)\n"):
    gh._caller = rook
    return str(asyncio.run(gh.build(program)))


def test_the_package_is_what_prime_loads_as_a_python_skill() -> None:
    root = (SKILL_ROOT / "SKILL.md").read_text(encoding="utf-8", errors="strict")
    project = tomllib.loads((SKILL_ROOT / "pyproject.toml").read_text(encoding="utf-8"))
    assert root.startswith("---\nname: gh\n")
    assert project["project"]["name"] == "gh"
    assert project["project"]["dependencies"] == []
    assert project["tool"]["hatch"]["build"]["targets"]["wheel"]["packages"] == ["src/gh"]


def test_the_skill_says_what_it_must_not_be_used_for() -> None:
    root = (SKILL_ROOT / "SKILL.md").read_text(encoding="utf-8")
    assert "did not build" in root
    assert "gh_edit" in root
    assert "readonly" in root


def _guids(rook):
    return {o.InstanceGuid for o in rook.doc.Objects}


def _by_nick(rook, nick):
    return next(o for o in rook.doc.Objects if o.NickName == nick)


def _check(gh, *names, **kwargs):
    return str(asyncio.run(gh.check(*names, **kwargs)))


def test_an_empty_canvas_is_built_from_the_top(gh) -> None:
    rook = FakeRook()
    assert _build(gh, rook).startswith("BUILT 4 of 4 components, 3 wires.")
    assert min(c["pos"][1] for c in rook.edits[0]["create"]) == 60


@pytest.mark.parametrize("locked", [True, False])
def test_a_build_goes_below_what_the_user_already_has(gh, locked) -> None:
    rook = FakeRook(Obj("panel", "mine", 792.4), locked=locked)
    for _ in range(2):  # and does not creep down the canvas when it is rebuilt
        assert _build(gh, rook).startswith("BUILT 4 of 4")
        assert min(c["pos"][1] for c in rook.edits[-1]["create"]) == pytest.approx(892.4)


def test_a_rebuild_replaces_only_the_previous_build_and_can_be_undone(gh) -> None:
    mine = Obj("panel", "mine")
    rook = FakeRook(mine)
    _build(gh, rook)
    first = _guids(rook) - {mine.InstanceGuid}
    assert rook.doc.undo == []

    report = _build(gh, rook)
    assert report.startswith("BUILT 4 of 4")
    assert mine.InstanceGuid in _guids(rook) and not first & _guids(rook)
    assert len(rook.doc.Objects) == 5
    assert [set(u) for u in rook.doc.undo] == [first]


@pytest.mark.parametrize("fault", ["snapshot", "component", "wire"])
def test_a_failed_rebuild_leaves_the_previous_build_as_it_was(gh, fault) -> None:
    rook = FakeRook()
    _build(gh, rook)
    before = _guids(rook)
    rook.edit_fault = fault

    report = _build(gh, rook)
    assert report.startswith("NOT BUILT")
    assert "BUILT 4" not in report
    assert _guids(rook) == before
    assert "count" in _check(gh, set={"count": 3})  # still known and still usable
    assert _build(gh, rook).startswith("BUILT 4 of 4")
    assert len(rook.doc.Objects) == 4


def test_leftovers_that_could_not_be_removed_are_named_and_tried_again(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    old = _guids(rook)
    rook.doc.stuck = {_by_nick(rook, "count").InstanceGuid}

    assert "STILL ON THE CANVAS: 1 component" in _build(gh, rook)
    rook.doc.stuck = set()
    _build(gh, rook)
    assert len(rook.doc.Objects) == 4 and not old & _guids(rook)


@pytest.mark.parametrize("direction", ["out", "in"])
def test_wires_the_user_made_are_never_cut(gh, direction) -> None:
    mine = Obj("panel", "my panel")
    rook = FakeRook(mine)
    _build(gh, rook)
    count = _by_nick(rook, "count")
    wire(*((count, 0, mine, 0) if direction == "out" else (mine, 0, count, 0)))
    before, edits = _guids(rook), len(rook.edits)

    report = _build(gh, rook)
    assert report.startswith("NOT BUILT, the canvas is unchanged")
    assert "my panel" in report and "count" in report and "gh_edit" in report
    assert _guids(rook) == before and len(rook.edits) == edits
    assert (mine.Sources or mine.Recipients) == [count]


@pytest.mark.parametrize("copy", [False, True])
def test_a_build_belongs_to_the_document_it_was_made_in(gh, copy) -> None:
    """A saved copy has the same document id and component ids; only Grasshopper's runtime id differs."""
    rook = FakeRook()
    _build(gh, rook)
    first = rook.doc
    second = Document(first.DocumentID if copy else None, runtime_id=1)
    second.Objects = list(first.Objects) if copy else []
    rook.canvas.document = second

    assert "Nothing has been built" in _check(gh, set={"count": 3})
    assert _build(gh, rook).startswith("BUILT 4 of 4")
    assert len(second.Objects) == (8 if copy else 4)
    assert len(first.Objects) == 4

    rook.canvas.document = first
    assert _check(gh).startswith("0 errors")
    _build(gh, rook)
    assert len(first.Objects) == 4


def test_a_document_switched_during_the_build_is_not_touched(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    first, second = rook.doc, Document(runtime_id=1)
    before = _guids(rook)
    rook.before_edit = lambda: setattr(rook.canvas, "document", second)

    report = _build(gh, rook)
    assert report.startswith("NOT BUILT") and "Another Grasshopper document became active" in report
    assert second.Objects == [] and {o.InstanceGuid for o in first.Objects} == before


def test_no_open_canvas_is_named_and_nothing_is_sent(gh) -> None:
    rook = FakeRook()
    rook.canvas.document = None
    report = _build(gh, rook)
    assert report.startswith("NOT BUILT")
    assert "gh_document_new" in report
    assert rook.edits == []


@pytest.mark.parametrize("switch", ["document", "everywhere"])
def test_a_solver_the_user_switched_off_stays_off(gh, switch) -> None:
    rook = FakeRook()
    _build(gh, rook)
    if switch == "document":
        rook.doc.Enabled = False
    else:
        rook.canvas.solver_on = False
    solved, before = len(rook.doc.solutions), _guids(rook)

    assert "solver is switched off" in _check(gh, set={"count": 3})
    report = _build(gh, rook)
    assert report.startswith("NOT BUILT, the canvas is unchanged") and "solver is switched off" in report
    assert rook.doc.Enabled is (switch != "document")
    assert len(rook.doc.solutions) == solved and _guids(rook) == before


def test_only_the_skills_own_components_are_recalculated(gh) -> None:
    mine = Obj("component", "slow script", outputs=[("out", [])])
    rook = FakeRook(mine)
    _build(gh, rook)
    _check(gh)
    _check(gh, set={"count": 3})
    assert mine.expired == 0
    assert not any(rook.doc.solutions)


TWO = "a = Slider(5, 0, 10)\nb = Slider(2, 0, 10)\non = Toggle(True)\nc = a + b\n"


def test_check_tries_values_and_puts_them_back(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, TWO)
    report = _check(gh, set={"a": 7, "b": 4, "on": False})
    assert report.startswith("TRIED a=7, b=4, on=False (now put back)")
    assert (_by_nick(rook, "a").Slider.Value, _by_nick(rook, "b").Slider.Value, _by_nick(rook, "on").Value) == (5, 2, True)


def test_check_changes_nothing_when_a_control_is_gone(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, TWO)
    rook.doc.RemoveObject(_by_nick(rook, "b"), False)
    solved = len(rook.doc.solutions)

    report = _check(gh, set={"a": 7, "b": 4})
    assert report.startswith("NOT TRIED") and "b" in report and "put back" not in report
    assert _by_nick(rook, "a").Slider.Value == 5 and _by_nick(rook, "a").Slider.Value is not None
    assert len(rook.doc.solutions) == solved


def test_check_puts_values_back_when_solving_fails(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, TWO)
    rook.doc.solve_error = "a component crashed"
    report = _check(gh, set={"a": 7})
    assert "a component crashed" in report and "(now put back)" in report
    assert _by_nick(rook, "a").Slider.Value == 5


def test_check_says_so_when_a_value_could_not_be_put_back(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, TWO)
    slider = _by_nick(rook, "a")
    slider.SetSliderValue = lambda v: setattr(slider.Slider, "Value", v) if v == 7 else None
    report = _check(gh, set={"a": 7, "b": 4})
    assert "COULD NOT PUT BACK: a" in report and "(now put back)" not in report
    assert _by_nick(rook, "b").Slider.Value == 2


def test_a_lost_answer_is_not_reported_as_put_back(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, TWO)
    run = rook.canvas.run

    def lost(code):
        out = run(code)
        return "" if '"set": {"' in code else out

    rook.canvas.run = lost
    report = _check(gh, set={"a": 7})
    assert "(now put back)" not in report and "NOT KNOWN" in report


def test_the_output_a_comparison_really_uses_is_reported(gh) -> None:
    report = _build(gh, FakeRook(), "x = Slider(5, 0, 10)\nok = x >= 5\n")
    line = next(x for x in report.splitlines() if x.strip().startswith("ok"))
    assert line.strip().startswith("ok.O1") and "end result" in line and "true" in line.lower()


def test_a_point_on_its_own_line_becomes_a_component(gh) -> None:
    assert _build(gh, FakeRook(), "p = (1, 2, 3)\n").startswith("BUILT 4 of 4")


def _solid(closed):
    return Goo("GH_Brep", types.SimpleNamespace(IsSolid=closed, area=1.0))


def _curve(closed):
    return Goo("GH_Curve", types.SimpleNamespace(IsClosed=closed, GetLength=lambda: 1.0))


@pytest.mark.parametrize(
    ("items", "says"),
    [
        ([_solid(True)] * 80 + [_solid(False)] * 20, ["closed solids 80 of 100", "first 80 of 100"]),
        ([_curve(True)] * 300 + [_curve(False)] * 50, ["closed 300 of 350", "first 300 of 350"]),
        ([_solid(True)] * 3, ["closed solids 3 of 3"]),
    ],
)
def test_nothing_measured_on_a_sample_is_passed_off_as_the_whole(gh, items, says) -> None:
    rook = FakeRook()
    _build(gh, rook)
    _by_nick(rook, "Series").Params.Output[0].VolatileData.items = items
    report = _check(gh)
    for text in says:
        assert text in report
    assert ("first" in report) == (len(says) > 1)


def test_a_program_with_a_mistake_never_touches_the_canvas(gh) -> None:
    rook = FakeRook()
    report = _build(gh, rook, "i = Serie(0, 1, 5)\nfor x in i:\n    y = x\n")
    assert report.startswith("NOT BUILT, the canvas is unchanged")
    assert "line 1" in report and "Series" in report and "line 2" in report
    assert rook.edits == [] and rook.scripts == []


def test_the_example_in_the_instructions_really_builds() -> None:
    """A model copies it as it stands, so a missing await would build nothing."""
    text = (SKILL_ROOT / "SKILL.md").read_text(encoding="utf-8")
    blocks = re.findall(r"```python\n(.*?)```", text, re.S)
    assert blocks and all("await gh.build(" in b for b in blocks if "gh.build(" in b)


def test_the_instructions_never_tell_the_model_to_delete_what_it_cannot_identify() -> None:
    text = (SKILL_ROOT / "SKILL.md").read_text(encoding="utf-8")
    assert "remove the old components" not in text
    assert "unless the user" in text
