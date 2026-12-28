"""The packaged `gh` skill: build Grasshopper definitions from a short text program."""

from __future__ import annotations

import asyncio
import concurrent.futures
import copy
import importlib.util
import json
import re
import sys
import time
import tomllib
import types
from pathlib import Path

import pytest

from tests.fake_grasshopper import Canvas, Document, Goo, Obj, _Data, wire

ROOT = Path(__file__).resolve().parents[2]
SKILL_ROOT = ROOT / "installer" / "agent-assets" / "prime-skills" / "gh"


COMPONENTS = {
    "Series": ("Sets", "SNC", ["S"]),
    "Addition": ("Maths", "AB", ["R"]),
    "LargerThan": ("Maths", "AB", [">", ">="]),
    "Round": ("Maths", "x", ["Nearest", "Floor", "Ceiling"]),
    "PolyLine": ("Curve", "VC", ["Pl"]),
    "Merge": ("Sets", ["D1", "D2"], ["R"]),
    "ConstructPoint": ("Vector", "XYZ", ["Pt"]),
}


class FakeRook:
    """Rook in front of a stand-in canvas. Scripts for Rhino really run; `edit_fault` spoils the next gh_edit."""

    def __init__(self, *own_work, locked=True):
        self.canvas, self.locked, self.pages = Canvas(Document()), locked, []
        self.old_companion = False  # it cannot tell two open copies of one file apart
        self.snapshotted = self.before_snapshot = None
        self.too_large = None  # more components than this do not fit into one answer
        self.edits, self.scripts, self.edit_fault, self.before_edit, self.after_edit = [], [], None, None, None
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
            if self.before_snapshot:
                self.before_snapshot()
            self.snapshotted = self.doc
            locked = {"ghDocumentId": self.doc.DocumentID} if self.locked else {}
            runtime = {} if self.old_companion else {"runtime_id": str(self.doc.RuntimeID)}
            return {"success": True, "data": {"epoch": 1, "document": {"name": "untitled", "path": "", **runtime}, **locked}}
        if name == "gh_edit":
            if self.locked and "expectedGhDocumentId" not in args:
                return {"success": False, "error": "gh_target_required"}
            if self.before_edit:
                self.before_edit()
            if self.locked and args["expectedGhDocumentId"] != self.doc.DocumentID:
                return {"success": False, "data": {"error": "gh_target_changed"}}
            if not self.old_companion and self.snapshotted not in (None, self.doc):
                return {"success": False, "data": {"error": "gh_target_changed"}}
            r = self._edit(args)
            if self.after_edit:
                self.after_edit()
            return r
        if name == "gh_status":
            return {"success": True, "data": {"document_id": self.doc.DocumentID}}
        assert name == "rhino_execute"
        code = args["code"]
        if "ObjectProxies" in code:
            a, b = map(int, re.search(r"proxies\[(\d+):(\d+)\]", code).groups())
            if self.too_large and b - a > self.too_large:
                return {"success": False, "error": "payload_too_large"}
            listed = [{"name": n, "category": c, "subCategory": "", "guid": n, "description": n} for n, (c, _, _) in COMPONENTS.items()]
            self.pages.append(len(listed[a:b]))
            out = {"total": len(listed), "components": listed[a:b]}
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
                obj.ComponentGuid = c["guid"]
                for port in obj.Params.Input if c["guid"] != "Merge" else ():
                    port.type = "GH_Number"
            else:
                obj = Obj(c["type"], c.get("nick", ""), y, value=c.get("value"))
                obj.UserText = c.get("content", "")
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
        # Everything was made, but Rook failed afterwards and has no single operation to blame.
        late, self.edit_fault = self.edit_fault == "late", None
        nicks = [{"nick": o.NickName} for o in self.doc.Objects]
        return {"success": not errors and not late, "data": {"edit_summary": summary, "components": nicks}}


def _load_skill(monkeypatch):
    monkeypatch.setattr(sys, "dont_write_bytecode", True)  # the source folder is what gets packaged
    spec = importlib.util.spec_from_file_location(
        "packaged_gh", SKILL_ROOT / "src/gh/__init__.py", submodule_search_locations=[]
    )
    module = importlib.util.module_from_spec(spec)
    monkeypatch.setitem(sys.modules, "packaged_gh", module)
    spec.loader.exec_module(module)
    return module


@pytest.fixture
def gh(monkeypatch):
    return _load_skill(monkeypatch)


def _build(gh, rook, program="count = Slider(5, 1, 9)\ni = Series(0, 1, count)\n", **options):
    gh._caller = rook
    return str(asyncio.run(gh.build(program, **options)))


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


@pytest.mark.parametrize("fault", ["snapshot", "component", "wire", "late"])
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

    report = _build(gh, rook)
    assert "STILL ON THE CANVAS: 1 component" in report
    assert "did not make" not in report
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


def test_a_switch_to_a_saved_copy_and_back_leaves_both_alone(gh) -> None:
    """An older companion cannot tell the copy from the original: they share the document id."""
    rook = FakeRook()
    rook.old_companion = True
    _build(gh, rook)
    first, copy = rook.doc, Document(rook.doc.DocumentID, runtime_id=1)
    theirs = copy.add(Obj("panel", "in the copy"))
    before = _guids(rook)
    rook.before_edit = lambda: setattr(rook.canvas, "document", copy)
    rook.after_edit = lambda: setattr(rook.canvas, "document", first)

    report = _build(gh, rook)
    assert report.startswith("NOT BUILT. This did not touch the previous build.") and "another open copy of this file: 4" in report
    assert _guids(rook) == before
    assert theirs in copy.Objects and len(copy.Objects) == 5


@pytest.mark.parametrize("locked", [True, False])
@pytest.mark.parametrize("moment", ["before_snapshot", "before_edit"])
def test_nothing_is_built_in_another_open_copy_of_the_file(gh, moment, locked) -> None:
    rook = FakeRook(locked=locked)
    _build(gh, rook)
    first, copy = rook.doc, Document(rook.doc.DocumentID, runtime_id=1)
    before, edits = _guids(rook), len(rook.edits)
    setattr(rook, moment, lambda: setattr(rook.canvas, "document", copy))

    report = _build(gh, rook)
    assert report.startswith("NOT BUILT") and "Another Grasshopper document became active" in report
    assert copy.Objects == [] and {o.InstanceGuid for o in first.Objects} == before and len(rook.edits) == edits


@pytest.mark.parametrize("lost", ["component", "wire"])
def test_the_previous_build_goes_only_once_the_new_one_is_really_there(gh, lost) -> None:
    """The user can press Undo between Rook's edit and the last step."""
    rook = FakeRook()
    _build(gh, rook)
    before = _guids(rook)

    def undo():
        new = next(o for o in rook.doc.Objects if o.InstanceGuid not in before and o.kind == "component")
        if lost == "component":
            rook.doc.RemoveObject(new, False)
        else:
            new.Params.Input[0].Sources.clear()

    rook.after_edit = undo
    assert _build(gh, rook).startswith("NOT BUILT. This did not touch the previous build.")
    assert _guids(rook) == before


def test_a_build_that_cannot_be_solved_does_not_replace_the_previous_one(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    before = _guids(rook)
    rook.after_edit = lambda: setattr(rook.doc, "solve_error", "a component crashed")
    report = _build(gh, rook)
    assert report.startswith("NOT BUILT. This did not touch the previous build.") and "a component crashed" in report
    assert _guids(rook) == before


def _spoil_new_parts(rook, before, **state):
    def spoil():
        new = next(o for o in rook.doc.Objects if o.InstanceGuid not in before and o.kind == "component")
        for name, value in state.items():
            setattr(new, name, value)

    rook.after_edit = spoil


def test_a_build_with_errors_does_not_replace_one_without(gh) -> None:
    """Grasshopper marks the component red and finishes the solution as usual."""
    rook = FakeRook()
    _build(gh, rook)
    before = _guids(rook)
    _spoil_new_parts(rook, before, errors=["Data conversion failed from Text to Number"])
    report = _build(gh, rook)
    assert report.startswith("NOT BUILT. This did not touch the previous build.")
    assert "1 errors" in report and "Data conversion failed" in report
    assert _guids(rook) == before
    rook.after_edit = None
    assert _check(gh).startswith("0 errors")


def test_a_build_with_errors_stays_when_there_is_nothing_better(gh) -> None:
    rook = FakeRook()
    for _ in range(2):  # the second one replaces a build that also had errors
        _spoil_new_parts(rook, _guids(rook), errors=["Data conversion failed"])
        report = _build(gh, rook)
        assert report.startswith("BUILT 4 of 4") and "1 errors" in report
        assert len(rook.doc.Objects) == 4


def test_an_interrupted_solution_does_not_count_as_solved(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    before = _guids(rook)
    rook.after_edit = lambda: setattr(rook.doc, "interrupted", True)
    report = _build(gh, rook)
    assert report.startswith("NOT BUILT. This did not touch the previous build.") and "NOT CALCULATED" in report
    assert _guids(rook) == before


@pytest.mark.parametrize("fault", ["wire", "solver", "solve", "closed"])
def test_a_first_build_that_fails_late_leaves_nothing_behind(gh, fault) -> None:
    rook = FakeRook()
    doc = rook.doc

    def break_it():
        if fault == "wire":
            next(o for o in doc.Objects if o.kind == "component").Params.Input[0].Sources.clear()
        elif fault == "solver":
            rook.canvas.solver_on = False
        elif fault == "solve":
            doc.solve_error = "a component crashed"
        else:
            rook.canvas.document = None

    rook.after_edit = break_it
    assert _build(gh, rook).startswith("NOT BUILT.")
    assert doc.Objects == []


def test_parts_are_only_called_removed_when_that_is_certain(gh, monkeypatch) -> None:
    rook = FakeRook()
    _build(gh, rook)
    rook.after_edit = lambda: setattr(rook.doc, "solve_error", "a component crashed")

    def refuse(*_):
        raise RuntimeError("no undo now")

    record, rook.doc.UndoUtil.RecordRemoveObjectEvent = rook.doc.UndoUtil.RecordRemoveObjectEvent, refuse
    report = _build(gh, rook)
    assert "4 of them could not be taken off again" in report
    assert len(rook.doc.Objects) == 8
    rook.after_edit, rook.doc.solve_error, rook.doc.UndoUtil.RecordRemoveObjectEvent = None, None, record
    assert _build(gh, rook).startswith("BUILT 4 of 4")
    assert len(rook.doc.Objects) == 4


def test_parts_in_a_saved_copy_belong_to_the_user(gh) -> None:
    rook = FakeRook()
    copies = []

    def save_as():
        copies.append(copy.deepcopy(rook.doc))
        copies[0].RuntimeID = 99
        rook.canvas.documents.append(copies[0])
        rook.doc.solve_error = "a component crashed"

    rook.after_edit = save_as
    report = _build(gh, rook)
    assert "taken off again" in report and "another open copy of this file: 4" in report
    assert rook.doc.Objects == [] and len(copies[0].Objects) == 4
    rook.after_edit = None
    _build(gh, rook)
    assert len(copies[0].Objects) == 4


def test_a_first_build_that_was_interrupted_is_not_called_built(gh) -> None:
    rook = FakeRook()
    rook.after_edit = lambda: setattr(rook.doc, "interrupted", True)
    assert _build(gh, rook).startswith("NOT BUILT.")
    assert rook.doc.Objects == []


def test_a_failed_calculation_without_a_message_is_an_error(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    before = _guids(rook)

    def fail():
        new = next(o for o in rook.doc.Objects if o.InstanceGuid not in before and o.kind == "component")
        new.on_solve = lambda: setattr(new, "Phase", "Failed")

    rook.after_edit = fail
    assert _build(gh, rook).startswith("NOT BUILT. This did not touch the previous build.")
    assert _guids(rook) == before


def test_an_output_the_library_does_not_know_does_not_break_the_report(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, TWO)
    node = _by_nick(rook, "Addition")
    node.Params.Output.extend(Obj("component", "x", outputs=[("A", []), ("B", [])]).Params.Output)
    assert ".O2" in _check(gh, "c") and _check(gh, set={"a": 4}).startswith("TRIED a=4")


def test_a_component_rook_cannot_describe_is_refused(gh, monkeypatch) -> None:
    rook = FakeRook()
    load = gh._load

    async def without(entries):
        await load(entries)
        gh._info.clear()

    monkeypatch.setattr(gh, "_load", without)
    report = _build(gh, rook)
    assert report.startswith("NOT BUILT, the canvas is unchanged") and "inputs and outputs" in report
    assert rook.edits == []


def test_a_report_that_fails_does_not_hide_a_failed_restore(gh, monkeypatch) -> None:
    rook = FakeRook()
    _build(gh, rook, TWO)
    a = _by_nick(rook, "a")
    _by_nick(rook, "Addition").on_solve = lambda: setattr(a.Slider, "Value", 9)

    def broken(_output):
        raise KeyError("x")

    monkeypatch.setattr(gh, "_fmt", broken)
    assert "COULD NOT PUT BACK: a" in _check(gh, set={"a": 7})


def test_parts_in_a_copy_are_left_alone_when_the_original_is_closed(gh) -> None:
    rook = FakeRook()

    def save_as_and_close():
        other = copy.deepcopy(rook.doc)
        other.RuntimeID = 99
        rook.canvas.documents.clear()
        rook.canvas.document = other

    rook.after_edit = save_as_and_close
    assert "another open copy" in _build(gh, rook)
    assert len(rook.doc.Objects) == 4


def test_a_list_with_a_slider_in_it_is_not_called_fixed(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, "x = Slider(1, 0, 5)\nparts = [x, 5]\nk = [1, 2]\ns = Series(0, 1, x)\n")
    assert "parts is a list of" in _check(gh, "parts") and "k is a fixed value" in _check(gh, "k") and "[1, 2]" in _check(gh, "k")


def test_text_can_be_looked_at(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    _by_nick(rook, "Series").Params.Output[0].VolatileData.items = [Goo("GH_String", "red"), Goo("GH_String", "blue")]
    assert "blue" in _check(gh, "i")


def test_errors_are_counted_one_by_one(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    _by_nick(rook, "Series").errors = ["one", "two", "three"]
    assert _check(gh).startswith("3 errors")


def test_a_plain_value_is_not_mistaken_for_a_control(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, 'k = 4\nn = Slider(3, 0, 10, name="k")\ns = Series(0, 1, n)\nt = Series(0, 1, k)\n')
    assert "k is a fixed value" in _check(gh, "k") and "k is a fixed value" in _check(gh, set={"k": 5})


def test_an_error_while_removing_the_previous_build_keeps_the_new_one(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    old, remove, stubborn = _guids(rook), rook.doc.RemoveObject, _by_nick(rook, "Series")

    def fails_once(obj, update):
        if obj is stubborn:
            raise RuntimeError("refused")
        return remove(obj, update)

    rook.doc.RemoveObject = fails_once
    report = _build(gh, rook)
    assert report.startswith("BUILT 4 of 4") and "STILL ON THE CANVAS: 1 component" in report
    assert len(rook.doc.Objects) == 5 and len(old & _guids(rook)) == 1


def _lose_answers(rook, count, then=lambda: None):
    """The last step runs, but its answer does not arrive, and neither do the next ones about it."""
    run, left = rook.canvas.run, [count]

    def lossy(code):
        out = run(code)
        if left[0] and ('"retire": [' in code or '"recall": "' in code):
            left[0] -= 1
            then()
            return ""
        return out

    rook.canvas.run = lossy


def test_after_a_lost_answer_rhino_still_knows_the_result(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    old, solutions = _guids(rook), len(rook.doc.solutions)
    _lose_answers(rook, 1)
    report = _build(gh, rook)
    assert report.startswith("BUILT 4 of 4") and "0 errors" in report
    assert len(rook.doc.Objects) == 4 and not old & _guids(rook)
    assert len(rook.doc.solutions) == solutions + 1  # nothing was run again to find out


@pytest.mark.parametrize("event", ["paused", "other document", "no document", "solve"])
def test_a_finished_build_survives_whatever_follows_a_lost_answer(gh, event) -> None:
    rook = FakeRook()
    doc = rook.doc
    _build(gh, rook)
    old = {o.InstanceGuid for o in doc.Objects}

    def then():
        if event == "paused":
            rook.canvas.solver_on = False
        elif event == "solve":
            doc.solve_error = "a component crashed"
        else:
            rook.canvas.document = Document() if event == "other document" else None

    _lose_answers(rook, 1, then)
    assert _build(gh, rook).startswith("BUILT 4 of 4")
    assert len(doc.Objects) == 4 and not old & {o.InstanceGuid for o in doc.Objects}


def test_a_lost_refusal_leaves_the_previous_build_and_nothing_else(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    before = _guids(rook)
    _spoil_new_parts(rook, before, errors=["bad"])
    _lose_answers(rook, 1)
    report = _build(gh, rook)
    assert report.startswith("NOT BUILT. This did not touch the previous build.") and "bad" in report
    assert _guids(rook) == before


@pytest.mark.parametrize("lost", [1, 2])
def test_a_part_that_disappears_meanwhile_proves_nothing(gh, lost) -> None:
    """The user deletes a part of the good build while the refusal of the next one is still unknown."""
    rook = FakeRook()
    _build(gh, rook, "note = Panel(1)\ncount = Slider(5, 1, 9)\ni = Series(0, 1, count)\n")
    good = _guids(rook)
    note = next(o.InstanceGuid for o in rook.doc.Objects if o.kind == "panel" and not o.Recipients)
    _spoil_new_parts(rook, good, errors=["bad B"])
    _lose_answers(rook, lost, lambda: [rook.doc.RemoveObject(o, False) for o in rook.doc.Objects if o.InstanceGuid == note])
    _build(gh, rook)
    good &= _guids(rook)
    assert len(good) == 4
    if lost == 2:
        assert "was not built" in _build(gh, rook)
    _spoil_new_parts(rook, _guids(rook), errors=["bad C"])
    report = _build(gh, rook)
    assert report.startswith("NOT BUILT.") and "1 of the 5 components of the previous build was already gone" in report
    assert _guids(rook) == good


def test_a_result_that_cannot_be_read_yet_is_asked_for_again(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    good = _guids(rook)
    _spoil_new_parts(rook, good, errors=["bad B"])
    _lose_answers(rook, 4)
    report = _build(gh, rook)
    assert "NOT KNOWN" in report and not report.startswith("BUILT")
    assert _check(gh).startswith("NOT CHECKED") and "NOT TRIED" in _check(gh, set={"n": 4})
    assert _guids(rook) == good  # the refused build undid itself, whoever hears of it
    report = _check(gh)  # now Rhino answers
    assert "NOT BUILT. This did not touch the previous build." in report and "bad B" in report
    assert _guids(rook) == good
    assert _check(gh).startswith("0 errors")


@pytest.mark.parametrize("wired", [False, True])
def test_a_step_that_never_ran_can_not_run_later(gh, wired) -> None:
    """The request is only delayed. By then its parts are gone, or still there because the user wired one."""
    rook = FakeRook()
    _build(gh, rook)
    good, run, late = _guids(rook), rook.canvas.run, []

    def delayed(code):
        if '"retire": [' not in code:
            return run(code)
        late.append(code)
        if wired:
            new = next(o for o in rook.doc.Objects if o.InstanceGuid not in good and o.kind == "component")
            wire(new, 0, rook.doc.add(Obj("panel", "mine")), 0)
        return ""

    rook.canvas.run = delayed
    report = _build(gh, rook)
    assert report.startswith("NOT BUILT. This did not touch the previous build.") and "4 of them were left on the canvas" in report
    after = _guids(rook)
    run(late[0])
    assert _guids(rook) == after and good <= after
    assert len(after) == (9 if wired else 8)
    rook.canvas.run = run
    if not wired:
        assert _build(gh, rook).startswith("NOT BUILT, the canvas is unchanged") and _guids(rook) == after
        assert _build(gh, rook, beside=True).startswith("BUILT 4 of 4") and after < _guids(rook)


def test_a_finished_step_does_not_run_twice(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    run = rook.canvas.run
    rook.canvas.run = lambda code: [run(code), run(code)][1] if '"retire": [' in code else run(code)
    solutions = len(rook.doc.solutions)
    assert _build(gh, rook).startswith("BUILT 4 of 4")
    assert len(rook.doc.Objects) == 4 and len(rook.doc.solutions) == solutions + 1


def test_a_result_is_kept_however_much_is_built_meanwhile(gh, monkeypatch) -> None:
    rook = FakeRook()
    _build(gh, rook)
    first, run = rook.doc, rook.canvas.run
    _lose_answers(rook, 2)
    assert "NOT KNOWN" in _build(gh, rook)
    made = _guids(rook)
    rook.canvas.run, rook.canvas.document = run, Document(runtime_id=1)
    other = _load_skill(monkeypatch)
    for _ in range(30):
        assert _build(other, rook).startswith("BUILT")
    rook.canvas.document = first
    assert "BUILT 4 of 4" in _check(gh) and "NOT BUILT" not in _check(gh)
    assert _guids(rook) == made


@pytest.mark.parametrize("finished", [False, True])
def test_without_a_record_nothing_is_removed(gh, finished) -> None:
    """No record proves nothing: Rhino may have forgotten it, or the step was cut off."""
    rook = FakeRook()
    _build(gh, rook)
    good = _guids(rook)
    if not finished:
        _spoil_new_parts(rook, good, errors=["bad B"])
    run = rook.canvas.run
    if finished:
        _lose_answers(rook, 2)
    else:  # cut off before it could undo anything
        rook.canvas.run = lambda code: "" if '"retire": [' in code or '"recall": "' in code else run(code)
    _build(gh, rook)
    rook.canvas.run = run
    rook.canvas.sticky.clear()
    there = _guids(rook)
    report = _check(gh)
    assert "NOT KNOWN" in report and "Nothing more was removed" in report
    assert _guids(rook) == there
    assert _check(gh).startswith("0 errors" if finished else "STILL ON THE CANVAS")
    assert _build(gh, rook).startswith("NOT BUILT, the canvas is unchanged")  # the user may have changed them meanwhile
    rook.after_edit = None
    assert _build(gh, rook, beside=True).startswith("BUILT 4 of 4")
    assert there < _guids(rook) and len(rook.doc.Objects) == len(there) + 4


def test_undoing_a_refused_build_never_reaches_another_document(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    good = _guids(rook)
    _spoil_new_parts(rook, good, errors=["bad B"])
    run = rook.canvas.run
    rook.canvas.run = lambda code: "" if '"retire": [' in code or '"recall": "' in code else run(code)
    _build(gh, rook)
    rook.canvas.run = run
    saved = copy.deepcopy(rook.doc)
    saved.RuntimeID = 99
    rook.canvas.documents.append(saved)
    for o in [o for o in rook.doc.Objects if o.InstanceGuid not in good]:
        rook.doc.RemoveObject(o, False)
    assert "NOT BUILT. This did not touch the previous build." in _check(gh)
    assert _guids(rook) == good and len(saved.Objects) == 8


@pytest.mark.parametrize("paused", [False, True])
def test_build_reports_an_unknown_result_before_anything_else(gh, paused) -> None:
    rook = FakeRook()
    _build(gh, rook)
    good = _guids(rook)
    _spoil_new_parts(rook, good, errors=["bad B"])
    _lose_answers(rook, 2)
    _build(gh, rook)
    rook.canvas.solver_on, rook.after_edit, edits = not paused, None, len(rook.edits)
    report = _build(gh, rook)
    assert "bad B" in report and "was not built" in report
    assert _guids(rook) == good and len(rook.edits) == edits


def test_an_unknown_result_in_another_document_waits_there(gh) -> None:
    rook = FakeRook()
    first = rook.doc
    _lose_answers(rook, 2)
    _build(gh, rook)
    rook.canvas.document = Document(runtime_id=1)
    assert "another Grasshopper document" in _check(gh)
    assert _build(gh, rook).startswith("BUILT 4 of 4")
    rook.canvas.document = first
    assert "This is how that build ended:\nBUILT 4 of 4" in _check(gh)


@pytest.mark.parametrize("times", [1, 99])
def test_an_error_after_the_removal_does_not_cost_the_new_build(gh, times) -> None:
    """The previous build is gone by then, so the new one is all there is."""
    rook = FakeRook()
    _build(gh, rook)
    old, find, left = _guids(rook), rook.doc.FindObject, [times]

    def fails(guid, top):
        if left[0] and str(guid) in old and not old & _guids(rook):
            left[0] -= 1
            raise RuntimeError("busy")
        return find(guid, top)

    rook.doc.FindObject = fails
    report = _build(gh, rook)
    assert report.startswith("BUILT 4 of 4") and "did not touch" not in report
    assert len(rook.doc.Objects) == 4 and not old & _guids(rook)
    rook.doc.FindObject = find
    assert _check(gh).startswith("0 errors")


@pytest.mark.parametrize("fault", ["wire", "solve"])
def test_what_a_failed_first_build_left_behind_is_not_forgotten(gh, fault) -> None:
    rook = FakeRook()

    def stuck():
        rook.doc.stuck = _guids(rook)
        if fault == "solve":
            rook.doc.solve_error = "a component crashed"

    rook.after_edit, rook.edit_fault = stuck, "wire" if fault == "wire" else None
    assert "4 of them could not be taken off" in _build(gh, rook)
    report = _check(gh)
    assert "Nothing has been built" in report and "STILL ON THE CANVAS: 4 components" in report
    rook.after_edit = lambda: setattr(rook.doc, "solve_error", "a component crashed")
    report = _build(gh, rook)
    assert "taken off again" in report and "STILL ON THE CANVAS: 4 components" in report


def test_a_trial_says_when_the_canvas_was_not_recalculated(gh) -> None:
    """Esc pressed while the old values were calculated again."""
    rook = FakeRook()
    _build(gh, rook, TWO)
    solve, count = rook.doc.NewSolution, [0]

    def second_is_interrupted(expire_all):
        count[0] += 1
        rook.doc.interrupted = count[0] == 2
        solve(expire_all)
        rook.doc.interrupted = False

    rook.doc.NewSolution = second_is_interrupted
    report = _check(gh, set={"a": 7})
    assert "TRIED a=7 (now put back)" in report and "AFTER PUTTING BACK" in report
    report = _check(gh)
    assert "NOT CALCULATED" not in report and "AFTER PUTTING BACK" not in report
    assert "AFTER PUTTING BACK" not in _check(gh, set={"a": 7})


def test_calls_at_the_same_time_wait_for_each_other(gh) -> None:
    rook = FakeRook()

    async def slow(name, args):
        await asyncio.sleep(0)
        r = await rook(name, args)
        await asyncio.sleep(0)
        return r

    gh._caller = slow

    async def together():
        return await asyncio.gather(gh.build("a = Slider(1, 0, 5)\nb = Series(0, 1, a)\n"), gh.build(TWO), gh.check())

    first, second, checked = map(str, asyncio.run(together()))
    assert first.startswith("BUILT 2 of 2") or first.startswith("BUILT 4 of 4")
    assert second.startswith("BUILT 4 of 4") and "0 errors" in checked
    assert len(rook.doc.Objects) == 4
    assert _build(gh, rook).startswith("BUILT 4 of 4")  # also in another event loop
    assert len(rook.doc.Objects) == 4


def test_a_large_component_library_is_read_in_pages(gh, monkeypatch) -> None:
    monkeypatch.setattr(gh, "_PAGE", 5)
    rook = FakeRook()
    assert _build(gh, rook).startswith("BUILT 4 of 4")
    assert max(rook.pages) <= 5 and sum(rook.pages) == len(COMPONENTS)


def test_a_waiting_result_is_named_beside_another_build(gh) -> None:
    rook = FakeRook()
    _lose_answers(rook, 2)
    _build(gh, rook)
    rook.canvas.document = Document(runtime_id=1)
    assert _build(gh, rook).startswith("BUILT 4 of 4")
    report = _check(gh)
    assert "0 errors" in report and "another Grasshopper document" in report


def test_a_result_without_its_values_says_so(gh) -> None:
    rook = FakeRook()
    _lose_answers(rook, 2)
    _build(gh, rook)
    ((step, kept),) = rook.canvas.sticky["rook_gh_results"].items()
    kept = json.loads(kept)
    del kept["nodes"]
    rook.canvas.sticky["rook_gh_results"][step] = json.dumps(kept)
    report = _check(gh)
    assert "BUILT 4 of 4" in report and "KeyError" not in report and "values are no longer stored" in report


ONE = "count = Slider(5, 1, 9)\ni = Series(C=count)\n"


def _changes(gh, rook):
    """What a user can do to a generated definition, how the report names it, and the program that keeps it, if one can."""
    count, i = _by_nick(rook, "count"), _by_nick(rook, "Series")

    def unplug():
        i.Params.Input[2].Sources.clear()
        count.Recipients.clear()

    return {
        "wire": (lambda: wire(count, 0, i, 0), "count -> i.S", "count = Slider(5, 1, 9)\ni = Series(S=count, C=count)\n"),
        "unplugged": (unplug, "count -> i.C", "count = Slider(5, 1, 9)\ni = Series()\n"),
        "slider": (lambda: setattr(count.Slider, "Value", 7), "count is now 7", "count = Slider(7, 1, 9)\ni = Series(C=count)\n"),
        "range": (lambda: setattr(count.Slider, "Maximum", 20), "1 to 20", "count = Slider(5, 1, 20)\ni = Series(C=count)\n"),
        "typed": (lambda: setattr(i.Params.Input[1], "PersistentData", _Data([Goo("GH_Number", 3)])), "i.N", "count = Slider(5, 1, 9)\ni = Series(N=3, C=count)\n"),
        "flatten": (lambda: setattr(i.Params.Input[1], "DataMapping", "Flatten"), "i.N", None),
        "disabled": (lambda: setattr(i, "Locked", True), "i is now disabled", None),
    }


@pytest.mark.parametrize("what", ["wire", "unplugged", "slider", "range", "typed", "flatten", "disabled"])
def test_what_the_user_changed_in_a_build_is_never_lost_silently(gh, what) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    change, says, keeps = _changes(gh, rook)[what]
    change()
    before, edits = _guids(rook), len(rook.edits)
    report = _build(gh, rook, ONE)
    assert report.startswith("NOT BUILT, the canvas is unchanged") and says in report and "beside=True" in report
    assert _guids(rook) == before and len(rook.edits) == edits
    assert _check(gh).startswith("0 errors")
    if keeps:
        assert _build(gh, rook, keeps).startswith("BUILT")
        assert not before & _guids(rook)
    else:
        assert _build(gh, rook, ONE, beside=True).startswith("BUILT")
        assert before < _guids(rook)
    assert _build(gh, rook, keeps or ONE).startswith("BUILT")  # settled
    if not keeps:  # and only the new one was replaced
        assert before < _guids(rook) and len(_guids(rook)) == 4


LIST = "a = Slider(3, 1, 9)\nb = Slider(6, 1, 9)\ni = Series(C=[a, b])\n"


def test_the_order_of_wires_is_not_lost(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, LIST)
    _by_nick(rook, "Series").Params.Input[2].Sources.reverse()
    before = _guids(rook)
    report = _build(gh, rook, LIST)
    assert report.startswith("NOT BUILT, the canvas is unchanged") and "order" in report and "b, a" in report
    assert _guids(rook) == before
    assert _build(gh, rook, LIST.replace("[a, b]", "[b, a]")).startswith("BUILT")
    assert _build(gh, rook, LIST).startswith("BUILT")  # now it is the program that changes it


NUMBERS = [Goo("GH_Number", n) for n in range(1, 102)]


@pytest.mark.parametrize(
    "data, program",
    [
        (_Data(NUMBERS), f"[{', '.join(map(str, range(1, 101)))}]"),  # one is missing
        (_Data([Goo("GH_Number", 3), Goo("GH_Number", 4)], [1, 1]), "[3, 4]"),  # in two branches
        (_Data([Goo("GH_Number", 3), Goo("GH_Number", 4)]), '"3\\n4"'),  # one text, not two numbers
        (_Data([Goo("GH_Number", 3.14159265358979)]), "3.14159"),
        (_Data([Goo("GH_Curve", "Planar Curve")]), '"Planar Curve"'),
        (_Data([Goo("GH_Number", 3), None, Goo("GH_Number", 4)]), "[3, 4]"),
        (_Data([Goo("GH_Number", 2000000.001)]), "2000000.002"),
    ],
)
def test_values_that_only_look_the_same_are_not_taken_for_the_users(gh, data, program) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    _by_nick(rook, "Series").Params.Input[1].PersistentData = data
    before = _guids(rook)
    report = _build(gh, rook, f"count = Slider(5, 1, 9)\ni = Series(N={program}, C=count)\n")
    assert report.startswith("NOT BUILT") and "i.N" in report and "beside=True" in report
    assert _guids(rook) == before


def test_a_value_under_a_wire_is_refused_before_anything_is_made(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    _by_nick(rook, "Series").Params.Input[2].PersistentData = _Data([Goo("GH_Number", 5)])
    edits = len(rook.edits)
    assert _build(gh, rook, ONE).startswith("NOT BUILT, the canvas is unchanged")
    assert len(rook.edits) == edits


def test_a_long_list_of_values_can_be_taken_over(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    _by_nick(rook, "Series").Params.Input[1].PersistentData = _Data(NUMBERS)
    assert _build(gh, rook, f"count = Slider(5, 1, 9)\ni = Series(N={list(range(1, 102))}, C=count)\n").startswith("BUILT")


def test_text_is_not_taken_for_a_number_where_both_fit(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, "i = Merge(D1=1)\n")
    _by_nick(rook, "Merge").Params.Input[1].PersistentData = _Data([Goo("GH_Integer", 3)])
    assert _build(gh, rook, 'i = Merge(1, "3")\n').startswith("NOT BUILT")


def test_only_what_grasshopper_saves_counts_not_how_it_shows_it(gh) -> None:
    rook, value = FakeRook(), Goo("GH_Number", 3)
    rook.after_edit = lambda: setattr(_by_nick(rook, "Series").Params.Input[1], "PersistentData", _Data([value]))
    _build(gh, rook, ONE)
    rook.after_edit = None
    value.__class__ = type("Other", (Goo,), {"__str__": lambda self: "3.00"})
    assert _build(gh, rook, ONE).startswith("BUILT")


def test_a_changed_build_stays_as_it_is_beside_the_new_one(gh) -> None:
    """Whatever was changed, also what the skill can not see: nothing of it is touched."""
    rook = FakeRook()
    _build(gh, rook, ONE)
    old = _by_nick(rook, "Series")
    old.Params.Input[2].DataMapping, old.Params.Input[1].PersistentData = "Graft", types.SimpleNamespace()
    mine = rook.doc.add(Obj("panel", "mine"))
    wire(old, 0, mine, 0)
    before = _guids(rook)
    assert _build(gh, rook, ONE).startswith("NOT BUILT, the canvas is unchanged")
    report = _build(gh, rook, ONE, beside=True)
    assert report.startswith("BUILT") and "previous build" in report and "left on the canvas" in report
    assert before < _guids(rook) and old.Params.Input[2].DataMapping == "Graft" and mine.Sources
    new = _guids(rook) - before
    assert _build(gh, rook, ONE).startswith("BUILT")
    assert before < _guids(rook) and not new & _guids(rook)


def test_a_failed_build_beside_leaves_the_previous_one_known(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    before, run = _guids(rook), _cut_off(rook)
    _build(gh, rook, ONE, beside=True)
    rook.canvas.run = run
    assert "NOT BUILT" in _check(gh)
    assert before < _guids(rook) and "count" in _check(gh, "count")
    assert "beside=True" in _build(gh, rook, ONE)


def test_the_new_build_goes_below_the_one_it_leaves(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    _build(gh, rook, ONE, beside=True)
    first, second = ([c["pos"][1] for c in e["create"]] for e in rook.edits[-2:])
    assert min(second) > max(first)


@pytest.mark.parametrize("value, feed", [(5, "count"), (3, "count"), (1, "count + 0")])
def test_a_removed_wire_does_not_come_back_with_the_same_value(gh, value, feed) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    port = _by_nick(rook, "Series").Params.Input[2]
    port.Sources.clear()
    _by_nick(rook, "count").Recipients.clear()
    port.PersistentData = _Data([Goo("GH_Number", value)])
    _by_nick(rook, "count").Slider.Value = value
    before = _guids(rook)
    assert _build(gh, rook, f"count = Slider({value}, 1, 9)\ni = Series(C={feed})\n").startswith("NOT BUILT")
    assert _guids(rook) == before
    assert _build(gh, rook, f"count = Slider({value}, 1, 9)\ni = Series(C={value})\n").startswith("BUILT")


def test_a_fixed_value_is_not_kept_by_a_control_that_happens_to_have_it(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    _by_nick(rook, "Series").Params.Input[1].PersistentData = _Data([Goo("GH_Number", 5)])
    assert _build(gh, rook, "count = Slider(5, 1, 9)\ni = Series(N=count, C=count)\n").startswith("NOT BUILT")


def test_a_refusal_after_building_lists_every_change_too(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    _by_nick(rook, "Series").Params.Input[1].PersistentData = _Data([Goo("GH_Number", 3), None, Goo("GH_Number", 4)])
    _by_nick(rook, "count").Slider.Value = 7
    report = _build(gh, rook, "count = Slider(7, 1, 9)\ni = Series(N=[3, 4], C=count)\n")
    first, rest = report.split("Also changed")
    assert report.startswith("NOT BUILT. ") and "3, null, 4" in first and "count is now 7" in rest


def test_a_long_text_is_not_shown_as_if_it_were_all(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, "p = Panel(1)\ni = Series(C=p)\n")
    next(o for o in rook.doc.Objects if o.kind == "panel").UserText = "a" * 5000 + "END"
    report = _build(gh, rook, "p = Panel(1)\ni = Series(C=p)\n")
    assert "END" not in report and "5003 characters" in report


def test_small_and_large_numbers_are_told_apart(gh) -> None:
    rook = FakeRook()
    rook.after_edit = lambda: setattr(_by_nick(rook, "Series").Params.Output[0], "VolatileData", _Data([Goo("GH_Number", x) for x in (0.00001, 0.00002, 2000000.001)]))
    report = _build(gh, rook, ONE)
    assert "1e-05 to 2000000.001" in report
    assert "[1e-05, 2e-05, 2000000.001]" in _check(gh, "i")


def test_new_parts_that_cannot_be_read_do_not_count_as_keeping_a_change(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    old = _by_nick(rook, "Series")
    old.Params.Input[1].PersistentData = _Data([Goo("GH_Number", 3)])

    def unreadable():
        new = next(o for o in rook.doc.Objects if o.kind == "component" and o is not old)
        new.Params.Input[0].PersistentData = data = _Data([])
        data.broken = True

    rook.after_edit, before = unreadable, _guids(rook)
    assert _build(gh, rook, "count = Slider(5, 1, 9)\ni = Series(N=3, C=count)\n").startswith("NOT BUILT.")
    assert _guids(rook) == before


def test_a_value_typed_in_place_of_a_wire_can_be_taken_over(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    port = _by_nick(rook, "Series").Params.Input[2]
    port.Sources.clear()
    _by_nick(rook, "count").Recipients.clear()
    port.PersistentData = _Data([Goo("GH_Number", 3)])
    report = _build(gh, rook, ONE)
    assert "was removed" in report and "i.C is now 3" in report
    assert _build(gh, rook, "count = Slider(5, 1, 9)\ni = Series(C=4)\n").startswith("NOT BUILT")
    assert _build(gh, rook, "count = Slider(5, 1, 9)\ni = Series(C=3)\n").startswith("BUILT")


def test_an_added_wire_is_named_with_its_place(gh) -> None:
    rook = FakeRook()
    program = LIST.replace("i = ", "c = Slider(2, 1, 9)\ni = ")
    _build(gh, rook, program)
    port = _by_nick(rook, "Series").Params.Input[2]
    port.Sources.reverse()
    wire(_by_nick(rook, "c"), 0, _by_nick(rook, "Series"), 2)
    assert "i.C is now b, a, c" in _build(gh, rook, program)
    assert _build(gh, rook, program.replace("[a, b]", "[b, a, c]")).startswith("BUILT")


ROWS = 'rows = Series(C=Slider(5, 1, 20, name="Rows"))\n'


@pytest.mark.parametrize(
    "first, second",
    [
        (ROWS, 'columns = Series(C=Slider(10, 1, 20, name="Columns"))\n' + ROWS),
        (ROWS, ROWS.replace("(5", "(10")),  # looks right, but nothing says that it is the same slider
        (
            "rows = [Slider(5, 1, 20), Slider(6, 1, 20)]\ncolumns = [Slider(10, 1, 20), Slider(8, 1, 20)]\ngrid = Merge(rows, columns)\n",
            "rows = [Slider(5, 1, 20), Slider(6, 1, 20)]\ncolumns = [Slider(10, 1, 20), Slider(8, 1, 20)]\ngrid = Merge(columns, rows)\n",
        ),
        ("a = [5, 6]\nb = [10, 8]\ngrid = Merge(a, b)\n", "a = [5, 6]\nb = [10, 8]\ngrid = Merge(b, a)\n"),
    ],
)
def test_a_change_to_a_part_without_a_name_is_never_taken_for_kept(gh, first, second) -> None:
    rook = FakeRook()
    _build(gh, rook, first)
    part = next(o for o in rook.doc.Objects if o.kind != "component")
    if part.kind == "slider":
        part.Slider.Value = 10
    else:
        part.UserText = "10\n8"
    before = _guids(rook)
    report = _build(gh, rook, second)
    assert report.startswith("NOT BUILT, the canvas is unchanged") and "no program can have this" in report
    assert before == _guids(rook)


@pytest.mark.parametrize("feed", ["p", "Panel(5)"])
def test_a_shared_panel_does_not_bring_a_removed_wire_back(gh, feed) -> None:
    rook, program = FakeRook(), "p = Panel(5)\ni = Series(N=p)\nj = Series(N=p)\n"
    _build(gh, rook, program)
    panel, i = (next(o for o in rook.doc.Objects if o.kind == k) for k in ("panel", "component"))
    port = i.Params.Input[1]
    port.Sources.clear()
    panel.Recipients.remove(port)
    port.PersistentData = _Data([Goo("GH_Number", 5)])
    before = _guids(rook)
    assert _build(gh, rook, program.replace("i = Series(N=p)", f"i = Series(N={feed})")).startswith("NOT BUILT")
    assert _guids(rook) == before
    assert _build(gh, rook, program.replace("i = Series(N=p)", "i = Series(N=5)")).startswith("BUILT")


def test_a_literal_that_is_shared_meanwhile_is_not_a_fixed_value(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    _by_nick(rook, "Series").Params.Input[1].PersistentData = _Data([Goo("GH_Number", 5)])
    before = _guids(rook)

    def meddle():
        new = [o for o in rook.doc.Objects if o.InstanceGuid not in before]
        wire(next(o for o in new if o.kind == "panel"), 0, next(o for o in new if o.kind == "component"), 0)

    rook.after_edit = meddle
    assert _build(gh, rook, ONE.replace("C=", "N=5, C=")).startswith("NOT BUILT")
    assert before <= _guids(rook)


def test_a_wire_from_a_part_without_a_name_is_called_impossible(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, "a = Series(C=Slider(5, 1, 20))\nb = Series()\n")
    slider, b = (next(o for o in rook.doc.Objects if o.kind == "slider"), [o for o in rook.doc.Objects if o.kind == "component"][1])
    wire(slider, 0, b, 2)
    report = _build(gh, rook, "count = Slider(5, 1, 20)\na = Series(C=count)\nb = Series(C=count)\n")
    assert "no program can have this" in next(x for x in report.splitlines() if "-> b.C" in x)


def test_a_range_of_close_numbers_is_not_shown_as_one(gh) -> None:
    rook = FakeRook()
    rook.after_edit = lambda: setattr(_by_nick(rook, "Series").Params.Output[0], "VolatileData", _Data([Goo("GH_Number", x) for x in (1.0, 1.000001)]))
    assert "values 1 to 1.000001" in _build(gh, rook, ONE)


def test_building_beside_does_not_look_at_the_wires_of_the_previous_build(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    port = types.SimpleNamespace(VolatileData=_Data([]), Attributes=None)  # belongs to nothing any more
    _by_nick(rook, "Series").Params.Input[1].Sources.append(port)
    assert _build(gh, rook, ONE, beside=True).startswith("BUILT")


def test_a_wire_from_a_part_without_a_name_is_not_moved_to_another(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, "a = Series(C=Slider(5, 1, 20))\nb = Series(C=Slider(6, 1, 20))\n")
    slider, b = (next(o for o in rook.doc.Objects if o.kind == "slider"), [o for o in rook.doc.Objects if o.kind == "component"][1])
    wire(slider, 0, b, 1)
    before = _guids(rook)
    assert _build(gh, rook, "z = Slider(1, 1, 20)\nslider = Slider(9, 1, 20)\na = Series(C=Slider(5, 1, 20))\nb = Series(N=slider, C=Slider(6, 1, 20))\n").startswith("NOT BUILT")
    assert _guids(rook) == before


def test_the_refusal_says_which_changes_no_program_can_have(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    _by_nick(rook, "Series").Params.Input[1].Reverse = True
    _by_nick(rook, "count").Slider.Value = 7
    lines = _build(gh, rook, ONE).splitlines()
    assert "no program can" in next(x for x in lines if "Reverse" in x) and "no program can" not in next(x for x in lines if "is now 7" in x)
    assert "gh_edit" in "".join(lines)


def test_a_literal_that_got_a_source_meanwhile_is_not_a_fixed_value(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    port = _by_nick(rook, "Series").Params.Input[2]
    port.Sources.clear()
    _by_nick(rook, "count").Recipients.clear()
    port.PersistentData = _Data([Goo("GH_Number", 5)])
    before = _guids(rook)

    def meddle():
        new = [o for o in rook.doc.Objects if o.InstanceGuid not in before]
        wire(next(o for o in new if o.kind == "slider"), 0, next(o for o in new if o.kind == "panel"), 0)

    rook.after_edit = meddle
    assert _build(gh, rook, "count = Slider(5, 1, 9)\ni = Series(C=5)\n").startswith("NOT BUILT")
    assert before <= _guids(rook)


@pytest.mark.parametrize("text", ["3.141592653589793", "pi", "0.12345678901234"])
def test_a_number_reaches_the_canvas_with_all_its_digits(gh, text) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    _by_nick(rook, "Series").Params.Input[1].PersistentData = _Data([Goo("GH_Number", {"pi": 3.141592653589793}.get(text) or float(text))])
    assert _build(gh, rook, f"count = Slider(5, 1, 9)\ni = Series(N={text}, C=count)\n").startswith("BUILT")


def test_a_fine_slider_keeps_its_value(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, "x = Slider(0.0004, 0.0, 1.0)\ni = Series(C=x)\n")
    assert float(_by_nick(rook, "x").Slider.Value) == 0.0004
    _build(gh, rook, "x = Slider(0.1 + 0.2, 0.0, 1.0)\ni = Series(C=x)\n")
    assert _by_nick(rook, "x").Slider.DecimalPlaces == 3


def test_a_slider_too_fine_for_grasshopper_is_refused(gh) -> None:
    rook = FakeRook()
    assert "8 decimals" in _build(gh, rook, "x = Slider(0.000000004, 0.0, 1.0)\ni = Series(C=x)\n")
    assert _build(gh, rook, "x = Slider(1 / 3, 0.0, 1.0)\ni = Series(C=x)\n").startswith("BUILT")
    assert _by_nick(rook, "x").Slider.DecimalPlaces == 8


def test_a_closer_look_tells_similar_numbers_apart_and_marks_short_text(gh) -> None:
    rook = FakeRook()
    numbers = (0.1234561, 0.1234562, 2000000.00001, 1e-11, 6.1e-17)
    rook.after_edit = lambda: setattr(_by_nick(rook, "Series").Params.Output[0], "VolatileData", _Data([Goo("GH_Number", x) for x in numbers]))
    _build(gh, rook, "p = Panel(\"" + "A" * 200 + "END\")\ni = Series(C=p)\n")
    assert "[0.1234561, 0.1234562, 2000000.00001, 1e-11, 0.0]" in _check(gh, "i")
    assert "203 characters" in _check(gh, "p")


def test_what_is_said_about_the_previous_build_beside_is_true(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    run = _cut_off(rook)
    _build(gh, rook, ONE, beside=True)
    rook.canvas.run = run
    rook.canvas.sticky.clear()
    report = _check(gh)
    assert "2 of its 2 components" in report and "0 of the build before" not in report and "left alone" in report
    rook.doc.RemoveObject(_by_nick(rook, "Series"), False)
    rook = FakeRook()
    _build(gh, rook, ONE)
    rook.doc.RemoveObject(_by_nick(rook, "Series"), False)
    report = _build(gh, rook, ONE, beside=True)
    assert "1 of the 2 components of the previous build" in report


def test_building_beside_does_not_read_the_previous_build(gh) -> None:
    """Its contents can be too large for one answer."""
    rook = FakeRook()
    _build(gh, rook, ONE)
    codes, run = [], rook.canvas.run
    rook.canvas.run = lambda code: codes.append(run(code)) or codes[-1]
    _build(gh, rook, ONE, beside=True)
    assert '"state": {}' in codes[0]


def test_a_calculated_slider_value_is_compared_as_the_slider_has_it(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, "x = Slider(0.5, 0.0, 1.0)\ni = Series(C=x)\n")
    _by_nick(rook, "x").Slider.Value = 0.3
    assert _build(gh, rook, "x = Slider(0.1 + 0.2, 0.0, 1.0)\ni = Series(C=x)\n").startswith("BUILT")


def test_a_document_that_cannot_be_read_does_not_make_the_open_one_closed(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    run = _cut_off(rook)
    _build(gh, rook, ONE)
    rook.canvas.run = run
    rook.canvas.sticky.clear()

    class Broken:
        @property
        def DocumentID(self):
            raise RuntimeError("busy")

    rook.canvas.documents.insert(0, Broken())
    report = _check(gh)
    assert "closed" not in report and "2 of its 2 components, 2 of the build before" in report
    home, rook.canvas.document = rook.doc, Document(runtime_id=5)
    rook.canvas.documents.remove(home)
    rook.canvas.document = home


def test_the_open_document_is_found_when_the_others_can_not_be_listed(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    run = _cut_off(rook)
    _build(gh, rook, ONE)
    rook.canvas.run = run
    rook.canvas.sticky.clear()

    class Failing(list):
        def __iter__(self):
            raise RuntimeError("busy")

    rook.canvas.documents = Failing(rook.canvas.documents)
    assert "2 of its 2 components, 2 of the build before" in _check(gh)


def test_a_component_without_outputs_is_described_as_such(gh, monkeypatch) -> None:
    monkeypatch.setitem(COMPONENTS, "Preview", ("Display", "G", []))
    rook = FakeRook()
    gh._caller = rook
    assert "no outputs" in str(asyncio.run(gh.ports("Preview")))
    report = _build(gh, rook, "p = Preview(1)\ni = Series(C=p)\n")
    assert report.startswith("NOT BUILT, the canvas is unchanged") and "Preview" in report and "no output" in report
    assert _build(gh, rook, "p = Preview(1)\n").startswith("BUILT")


def test_values_grasshopper_could_not_save_are_not_known(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    _by_nick(rook, "Series").Params.Input[1].PersistentData = data = _Data([Goo("GH_Number", 3)])
    data.broken = True
    report = _build(gh, rook, ONE)
    assert report.startswith("NOT BUILT, the canvas is unchanged") and "could not be read" in report


@pytest.mark.parametrize("program", ["a = Slider(3, 1, 9)\nb = Slider(6, 1, 9)\ni = Series(C=a)\nj = Series(C=b)\n", "a = Slider(3, 1, 9)\ni = Series(C=a)\n"])
def test_an_order_is_not_kept_by_a_part_of_it(gh, program) -> None:
    rook = FakeRook()
    _build(gh, rook, LIST)
    _by_nick(rook, "Series").Params.Input[2].Sources.reverse()
    before = _guids(rook)
    assert _build(gh, rook, program).startswith("NOT BUILT")
    assert _guids(rook) == before


def test_the_order_of_wires_in_a_leftover_is_not_lost(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, LIST)
    rook.doc.stuck = _guids(rook)
    assert _build(gh, rook, ONE).startswith("BUILT")
    rook.doc.stuck, old = set(), next(o for o in rook.doc.Objects if o.kind == "component" and len(o.Params.Input[2].Sources) == 2)
    old.Params.Input[2].Sources.reverse()
    before = _guids(rook)
    assert _build(gh, rook, ONE).startswith("NOT BUILT, the canvas is unchanged")
    assert _guids(rook) == before


def test_a_wire_is_not_kept_by_the_same_name_on_another_component(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    wire(_by_nick(rook, "count"), 0, _by_nick(rook, "Series"), 0)
    assert _build(gh, rook, "count = Slider(5, 1, 9)\ni = Addition(count, 1)\n").startswith("NOT BUILT")


def test_a_list_in_a_panel_is_not_kept_as_one_text(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, "i = Merge([1, 2])\n")
    next(o for o in rook.doc.Objects if o.kind == "panel").UserText = "3\n4"
    before = _guids(rook)
    report = _build(gh, rook, 'i = Merge("3\\n4")\n')
    assert report.startswith("NOT BUILT") and "text of" in report
    assert _guids(rook) == before
    assert _build(gh, rook, "i = Merge([3, 4])\n").startswith("NOT BUILT")  # it has no name


def test_the_smallest_step_of_a_large_slider_is_not_lost(gh) -> None:
    rook, program = FakeRook(), "x = Slider(2000000.0, 1999999.0, 2000001.0)\ni = Series(C=x)\n"
    _build(gh, rook, program)
    _by_nick(rook, "x").Slider.Value = 2000000.001
    report = _build(gh, rook, program)
    assert report.startswith("NOT BUILT") and "2000000.001" in report
    assert _build(gh, rook, program.replace("2000000.0,", "2000000.001,")).startswith("BUILT")


@pytest.mark.parametrize("name, value", [("UseDegrees", True), ("Expression", "x*2"), ("Invert", True), ("Unitize", True), ("Reparameterize", True)])
def test_a_setting_of_an_input_is_not_lost(gh, name, value) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    setattr(_by_nick(rook, "Series").Params.Input[1], name, value)
    report = _build(gh, rook, ONE)
    assert report.startswith("NOT BUILT, the canvas is unchanged") and name in report


def test_only_old_leftovers_survive_a_lost_build(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    old = rook.doc.stuck = _guids(rook)
    _build(gh, rook, ONE)
    rook.doc.stuck, run = set(), _cut_off(rook)
    _build(gh, rook, ONE)
    rook.canvas.run = run
    rook.canvas.sticky.clear()
    rook.doc.Objects[:] = [o for o in rook.doc.Objects if o.InstanceGuid in old]
    report = _check(gh)
    assert "0 of its 2" in report and "2 older" in report and "now shows" not in report
    assert "Nothing has been built" in _check(gh) and _guids(rook) == old


def test_unfinished_parts_that_cannot_be_looked_up_are_not_called_present(gh) -> None:
    rook = FakeRook()
    run, find = _cut_off(rook), rook.doc.FindObject
    _build(gh, rook, ONE)
    rook.canvas.run = run
    rook.doc.Objects.clear()

    def fails(*_):
        raise RuntimeError("busy")

    rook.doc.FindObject = fails
    report = _check(gh)
    assert "possibly" in report and "Build again" in report
    rook.doc.FindObject = find


def test_a_long_list_of_values_that_changes_during_the_build_is_noticed(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    port = _by_nick(rook, "Series").Params.Input[1]
    port.PersistentData = _Data(NUMBERS[:100])
    _build(gh, rook, ONE)
    rook.after_edit = lambda: setattr(port, "PersistentData", _Data(NUMBERS))
    program = f"count = Slider(5, 1, 9)\ni = Series(N={list(range(1, 101))}, C=count)\n"
    assert "changed meanwhile" in _build(gh, rook, program)


@pytest.mark.parametrize("value", ["False", "True", 1, None])
def test_only_a_real_true_builds_beside(gh, value) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    before = _guids(rook)
    report = _build(gh, rook, ONE, beside=value)
    assert report.startswith("NOT BUILT, the canvas is unchanged") and "beside" in report
    assert _guids(rook) == before


def test_a_range_can_change_around_the_value_the_user_chose(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    _by_nick(rook, "count").Slider.Value = 7
    assert _build(gh, rook, "count = Slider(7, 1, 20)\ni = Series(C=count)\n").startswith("BUILT")
    _by_nick(rook, "count").Slider.Maximum = 30
    assert _build(gh, rook, "count = Slider(8, 1, 20)\ni = Series(C=count)\n").startswith("NOT BUILT")
    assert _build(gh, rook, "count = Slider(8, 1, 30)\ni = Series(C=count)\n").startswith("BUILT")


def test_a_fault_with_an_old_part_does_not_leave_the_new_ones_unprotected(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    old, find = _guids(rook), rook.doc.FindObject

    def fails(guid, top):
        if str(guid) in old and not old & _guids(rook):
            raise RuntimeError("busy")
        return find(guid, top)

    rook.doc.FindObject = fails
    assert _build(gh, rook, ONE).startswith("BUILT")
    rook.doc.FindObject = find
    wire(_by_nick(rook, "count"), 0, _by_nick(rook, "Series"), 0)
    before = _guids(rook)
    report = _build(gh, rook, ONE)
    assert report.startswith("NOT BUILT, the canvas is unchanged") and "count -> i.S" in report
    assert _guids(rook) == before


def test_a_part_whose_state_was_never_read_is_not_removed_unasked(gh) -> None:
    rook = FakeRook()

    def unreadable():
        node = _by_nick(rook, "Series")
        node.Params.Input[1].PersistentData = types.SimpleNamespace()

    rook.after_edit = unreadable
    assert _build(gh, rook, ONE).startswith("BUILT")
    rook.after_edit = None
    _by_nick(rook, "Series").Params.Input[1].PersistentData = _Data([Goo("GH_Number", 3)])
    before = _guids(rook)
    report = _build(gh, rook, ONE)
    assert report.startswith("NOT BUILT, the canvas is unchanged") and "i: " in report and "not known" in report
    assert _guids(rook) == before
    assert _build(gh, rook, ONE, beside=True).startswith("BUILT") and before < _guids(rook)


def test_a_part_that_cannot_be_read_now_is_not_called_changed(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    port = _by_nick(rook, "Series").Params.Input[1]
    port.PersistentData = types.SimpleNamespace()
    report = _build(gh, rook, ONE)
    assert report.startswith("NOT BUILT, the canvas is unchanged") and "could not be read" in report and "now empty" not in report
    port.PersistentData = _Data([])
    del port.PersistentData
    assert _build(gh, rook, ONE).startswith("BUILT")


def _cut_off(rook):
    """The last step of the next build never reaches Rhino, and neither does the question how it ended."""
    run = rook.canvas.run
    rook.canvas.run = lambda code: "" if '"retire": [' in code or '"recall": "' in code else run(code)
    return run


@pytest.mark.parametrize("forgotten", [False, True])
def test_unfinished_parts_the_user_changed_are_not_removed(gh, forgotten) -> None:
    rook = FakeRook()
    run = _cut_off(rook)
    assert "NOT KNOWN" in _build(gh, rook, ONE)
    rook.canvas.run = run
    if forgotten:
        rook.canvas.sticky.clear()
    wire(_by_nick(rook, "count"), 0, _by_nick(rook, "Series"), 0)
    before = _guids(rook)
    _check(gh)
    assert _guids(rook) == before
    report = _build(gh, rook, ONE)
    assert report.startswith("NOT BUILT, the canvas is unchanged") and "beside=True" in report
    assert _guids(rook) == before
    assert _build(gh, rook, ONE, beside=True).startswith("BUILT") and before < _guids(rook)


def _hold(rook, *kinds):
    """These scripts stay in Rhino's queue: the caller gets no answer, and they can still be run later."""
    run, held = rook.canvas.run, []

    def queue(code):
        if any(f'"{k}": ' in code for k in kinds):
            held.append(code)
            return ""
        return run(code)

    rook.canvas.run = queue

    def release():
        rook.canvas.run = run
        for code in held:
            run(code)

    return release


def _ten_minutes_later(monkeypatch):
    now = time.time() + 600
    monkeypatch.setattr(time, "time", lambda: now)


def test_a_finish_that_runs_late_changes_nothing_the_user_did_meanwhile(gh, monkeypatch) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    good = _guids(rook)
    release = _hold(rook, "retire", "recall")
    assert "NOT KNOWN" in _build(gh, rook, ONE)
    before = _guids(rook)
    new = next(o for o in rook.doc.Objects if o.NickName == "count" and o.InstanceGuid not in good)
    new.SetSliderValue(7)
    _ten_minutes_later(monkeypatch)
    release()
    assert (new.Slider.Value, _guids(rook)) == (7, before)
    assert "Rhino never ran the last step" in _check(gh)


def test_a_discard_that_runs_late_removes_nothing(gh, monkeypatch) -> None:
    rook = FakeRook()
    rook.edit_fault = "wire"
    release = _hold(rook, "discard")
    assert _build(gh, rook).startswith("NOT BUILT")
    before = _guids(rook)
    assert before
    _by_nick(rook, "count").SetSliderValue(7)
    _ten_minutes_later(monkeypatch)
    release()
    assert _guids(rook) == before


def _starts_late(rook, kind):
    """Rhino gets to this script too late, but its answer still arrives."""
    run = rook.canvas.run
    rook.canvas.run = lambda code: run(re.sub(r'"until": [\d.]+', '"until": 0', code) if f'"{kind}": ' in code else code)


def test_a_late_look_says_that_nothing_was_done(gh) -> None:
    rook = FakeRook()
    _starts_late(rook, "begin")
    report = _build(gh, rook)
    assert report.startswith("NOT BUILT") and "Rhino was busy" in report
    assert rook.doc.Objects == [] and not rook.edits


def test_a_late_trial_says_that_nothing_was_tried(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    _starts_late(rook, "set")
    report = _check(gh, set={"count": 3})
    assert report.startswith("NOT TRIED, nothing was changed.") and "Rhino was busy" in report and "NOT KNOWN" not in report
    assert _by_nick(rook, "count").Slider.Value == 5


def test_a_late_discard_says_that_the_parts_are_still_there(gh) -> None:
    rook = FakeRook()
    rook.edit_fault = "wire"
    _starts_late(rook, "discard")
    report = _build(gh, rook)
    assert "still on the canvas" in report and "NOT KNOWN" not in report
    assert len(rook.doc.Objects) == 4


def test_a_wire_into_an_unfinished_build_is_not_lost(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    good, count = _guids(rook), _by_nick(rook, "count")

    def join():
        new = next(o for o in rook.doc.Objects if o.InstanceGuid not in good and o.kind == "component")
        wire(count, 0, new, 0)

    rook.after_edit = join
    assert _build(gh, rook, ONE).startswith("NOT BUILT.")
    rook.after_edit, before = None, _guids(rook)
    assert len(before) == 4
    assert _build(gh, rook, ONE).startswith("NOT BUILT, the canvas is unchanged")
    assert _guids(rook) == before


def test_a_part_that_survives_a_failed_cleanup_keeps_the_users_changes(gh) -> None:
    rook = FakeRook()
    record = rook.doc.UndoUtil.RecordRemoveObjectEvent

    def fails(*_):
        raise RuntimeError("busy")

    rook.doc.UndoUtil.RecordRemoveObjectEvent, rook.edit_fault = fails, "late"
    assert _build(gh, rook, ONE).startswith("NOT BUILT")
    rook.doc.UndoUtil.RecordRemoveObjectEvent = record
    _by_nick(rook, "count").Slider.Value = 7
    before = _guids(rook)
    assert len(before) == 2
    report = _build(gh, rook, ONE)
    assert report.startswith("NOT BUILT, the canvas is unchanged") and "is now 7" in report
    assert _guids(rook) == before


def test_a_lost_build_whose_parts_are_all_gone(gh) -> None:
    rook = FakeRook()
    run = _cut_off(rook)
    _build(gh, rook, ONE)
    rook.canvas.run = run
    rook.canvas.sticky.clear()
    rook.doc.Objects.clear()
    assert "Nothing of it is on the canvas" in _check(gh)
    assert _build(gh, rook, ONE).startswith("BUILT")


def test_parts_that_could_not_be_looked_up_are_not_called_present(gh) -> None:
    rook = FakeRook()
    find = rook.doc.FindObject

    def fails(guid, top):
        if not rook.doc.Objects:
            raise RuntimeError("busy")
        return find(guid, top)

    rook.doc.FindObject, rook.edit_fault = fails, "late"
    assert "possibly still on the canvas" in _build(gh, rook, ONE)


def test_a_call_from_another_event_loop_waits_for_the_whole_queue(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    other = []

    async def yielding(name, args):  # so that the second call gets into the queue
        await asyncio.sleep(0)
        return await rook(name, args)

    async def first():
        report = str(await gh.build(ONE))
        with concurrent.futures.ThreadPoolExecutor() as pool:  # this call has ended, the next one did not go on yet
            other.append(str(pool.submit(lambda: asyncio.run(gh.build(TWO))).result()))
        return report

    async def queue():
        return [str(r) for r in await asyncio.gather(first(), gh.build(ONE))]

    gh._caller = yielding
    assert all(r.startswith("BUILT") for r in asyncio.run(queue()))
    assert "still running" in other[0]
    assert len(rook.doc.Objects) == 2


def test_a_change_during_the_build_is_not_lost_either(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    before, count = _guids(rook), _by_nick(rook, "count")
    rook.after_edit = lambda: setattr(count.Slider, "Value", 7)
    report = _build(gh, rook, ONE)
    assert report.startswith("NOT BUILT.") and "changed meanwhile" in report
    assert _guids(rook) == before


def test_trying_a_control_is_not_a_change_by_the_user(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, TWO)
    _check(gh, set={"a": 7, "on": False})
    assert _build(gh, rook, TWO).startswith("BUILT")


def test_a_wire_to_a_leftover_is_not_lost(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, ONE)
    old = _by_nick(rook, "Series")
    rook.doc.stuck = {old.InstanceGuid}
    _build(gh, rook, ONE)
    rook.doc.stuck = set()
    wire(_by_nick(rook, "count"), 0, old, 0)
    before = _guids(rook)
    assert _build(gh, rook, ONE).startswith("NOT BUILT, the canvas is unchanged")
    assert _guids(rook) == before


def test_calls_from_two_event_loops_do_not_mix(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    inner = []

    async def second(name, args):
        if name == "gh_edit" and not inner:
            inner.append("")
            with concurrent.futures.ThreadPoolExecutor() as pool:
                inner[0] = str(pool.submit(lambda: asyncio.run(gh.build(TWO))).result())
        return await rook(name, args)

    gh._caller = second
    report = str(asyncio.run(gh.build("count = Slider(5, 1, 9)\ni = Series(0, 1, count)\n")))
    assert report.startswith("BUILT 4 of 4") and "still running" in inner[0]
    assert len(rook.doc.Objects) == 4


def test_a_page_that_is_too_large_is_asked_for_in_smaller_ones(gh, monkeypatch) -> None:
    monkeypatch.setattr(gh, "_PAGE", 400)
    rook = FakeRook()
    rook.too_large = 100
    monkeypatch.setitem(COMPONENTS, "Filler", ("Maths", [], []))
    for n in range(150):
        monkeypatch.setitem(COMPONENTS, f"Filler {n}", ("Maths", [], []))
    assert _build(gh, rook).startswith("BUILT 4 of 4")
    assert max(rook.pages) <= 100 and sum(rook.pages) == len(COMPONENTS)


def test_a_definition_that_breaks_when_the_old_values_return_is_reported(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, TWO)
    a, node = _by_nick(rook, "a"), _by_nick(rook, "Addition")
    node.on_solve = lambda: setattr(node, "errors", ["bad"] if a.Slider.Value == 5 else [])
    report = _check(gh, set={"a": 7})
    assert "now put back" in report and "AFTER PUTTING BACK" in report and "bad" in report


def test_what_could_not_be_looked_up_is_not_called_present(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    old, find = _guids(rook), rook.doc.FindObject

    def fails(guid, top):
        if str(guid) in old and not old & _guids(rook):
            raise RuntimeError("busy")
        return find(guid, top)

    rook.doc.FindObject = fails
    report = _build(gh, rook)
    assert "POSSIBLY STILL ON THE CANVAS: 4 components" in report
    assert "0 errors" in _check(gh)


def test_an_interrupted_removal_is_not_denied(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    remove, count = rook.doc.RemoveObject, [0]

    def cut_off(obj, update):
        count[0] += 1
        if count[0] == 2:
            raise KeyboardInterrupt
        return remove(obj, update)

    rook.doc.RemoveObject = cut_off
    run = rook.canvas.run

    def killed(code):
        try:
            return run(code)
        except KeyboardInterrupt:
            return ""

    rook.canvas.run = killed
    report = _build(gh, rook)
    assert "NOT KNOWN" in report and "Nothing was removed" not in report and "gh.check() now shows the build before" in report
    assert len(rook.doc.Objects) == 7


def test_a_fault_in_another_document_does_not_stop_the_cleanup(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    before, other = _guids(rook), Document(runtime_id=1)

    def broken(*_):
        raise RuntimeError("busy")

    other.FindObject = broken
    rook.canvas.documents.append(other)
    rook.edit_fault = "wire"
    report = _build(gh, rook)
    assert "taken off again" in report and "closed" not in report
    assert _guids(rook) == before


def test_leftovers_are_also_named_after_a_partial_edit(gh) -> None:
    rook = FakeRook()
    rook.after_edit, rook.edit_fault = lambda: setattr(rook.doc, "stuck", _guids(rook)), "wire"
    _build(gh, rook)
    rook.after_edit, rook.edit_fault = None, "wire"
    report = _build(gh, rook)
    assert "taken off again" in report and "STILL ON THE CANVAS: 4 components" in report


def test_leftovers_are_named_in_every_report(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    good = _guids(rook)
    _spoil_new_parts(rook, good, errors=["bad B"])
    spoil = rook.after_edit

    def stuck():
        spoil()
        rook.doc.stuck = _guids(rook) - good

    rook.after_edit = stuck
    assert "4 of them could not be taken off" in _build(gh, rook)
    for _ in range(2):
        assert "STILL ON THE CANVAS: 4 components" in _check(gh)


def test_a_cut_off_answer_is_no_answer(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, TWO)
    run = rook.canvas.run
    rook.canvas.run = lambda code: 'GHJSON{"doc": {"a": 1}, "x' if '"set": {"' in code else run(code)
    assert "NOT KNOWN" in _check(gh, set={"a": 7})


def test_parts_in_a_closed_document_are_not_called_removed(gh) -> None:
    rook = FakeRook()

    def close():
        rook.canvas.documents.clear()
        rook.canvas.document = None

    rook.after_edit = close
    report = _build(gh, rook)
    assert report.startswith("NOT BUILT") and "taken off again" not in report and "closed" in report


def test_what_could_not_be_removed_is_named_also_after_a_lost_answer(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    rook.doc.stuck = {_by_nick(rook, "Series").InstanceGuid}
    _lose_answers(rook, 1)
    assert "STILL ON THE CANVAS: 1 component" in _build(gh, rook)


def test_a_document_closed_after_a_lost_answer_breaks_nothing(gh) -> None:
    rook = FakeRook()
    _lose_answers(rook, 2)
    assert "NOT KNOWN" in _build(gh, rook)
    rook.canvas.documents.clear()
    rook.canvas.document = Document()
    assert _check(gh).startswith("Nothing has been built")
    assert _build(gh, rook).startswith("BUILT 4 of 4")


def test_text_on_the_canvas_is_not_mistaken_for_an_answer_from_rook(gh) -> None:
    rook = FakeRook(Obj("slider", "gh_target_changed", value=1), Obj("slider", "gh_target_required", value=1))
    assert _build(gh, rook).startswith("BUILT 4 of 4")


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


def test_check_never_runs_the_users_components_with_a_trial_value(gh) -> None:
    script, seen = Obj("component", "writes a file", inputs="x"), []
    rook = FakeRook(script)
    _build(gh, rook, TWO)
    a = _by_nick(rook, "a")
    wire(a, 0, script, 0)
    script.on_solve = lambda: seen.append(a.Slider.Value)

    report = _check(gh, set={"a": 7})
    assert report.startswith("NOT TRIED") and "writes a file" in report
    _check(gh)
    assert seen == []
    assert _check(gh, set={"b": 4}).startswith("TRIED b=4 (now put back)")
    assert seen == []


def test_put_back_is_confirmed_after_everything_has_run_again(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, TWO)
    a = _by_nick(rook, "a")
    _by_nick(rook, "Addition").on_solve = lambda: setattr(a.Slider, "Value", 9)
    assert "COULD NOT PUT BACK: a" in _check(gh, set={"a": 7})


def test_check_reports_the_value_that_was_really_tried(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, TWO)
    assert _check(gh, set={"a": 6.6}).startswith("TRIED a=7 (asked for 6.6) (now put back)")
    for wrong in ({"on": "False"}, {"a": "7"}, {"a": True}):
        assert _check(gh, set=wrong).startswith("NOT TRIED, nothing was changed")


def test_a_trial_that_breaks_off_does_not_claim_its_values(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, TWO)
    a = _by_nick(rook, "a")

    def refuse(_value):
        raise RuntimeError("refused")

    a.SetSliderValue = refuse
    report = _check(gh, set={"a": 7, "b": 3})
    assert report.startswith("THE TRIAL FAILED") and "a=7" not in report and "b=3" not in report
    del a.SetSliderValue
    run = rook.canvas.run
    rook.canvas.run = lambda code: "" if '"set": {' in code else run(code)
    assert not _check(gh, set={"b": 3}).startswith("TRIED")


def test_check_knows_every_name_the_program_used(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, "n = Slider(3, 0, 10)\nresult = Series(0, 1, n).S\nsame = result\nk = n\n")
    assert "  result: " in _check(gh, "result") and "  result: " in _check(gh, "same")
    assert _check(gh, set={"k": 5}).startswith("TRIED n=5")


def test_a_variable_keeps_its_name_when_an_unnamed_component_is_called_the_same(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, "total = Addition(Series(0, 1, 3), 1)\nseries = Slider(2, 0, 5)\nx = Addition(total, series)\n")
    assert _check(gh, set={"series": 4}).startswith("TRIED series=4")


def test_a_name_cannot_be_used_twice(gh) -> None:
    rook = FakeRook()
    report = _build(gh, rook, "n = Slider(1, 0, 10)\nn = Slider(3, 0, 10)\ns = Series(0, 1, n)\n")
    assert report.startswith("NOT BUILT, the canvas is unchanged") and "line 2" in report and "'n'" in report


def test_a_variable_wins_over_another_sliders_label(gh) -> None:
    rook = FakeRook()
    _build(gh, rook, 'a = Slider(1, 0, 10)\nb = Slider(2, 0, 10, name="a")\nc = a + b\n')
    assert _check(gh, "a", set={"a": 6}).startswith("TRIED a=6 (now put back)")
    _build(gh, rook, 'x = Slider(1, 0, 10, name="r")\ny = Slider(2, 0, 10, name="r")\nc = x + y\n')
    assert "x, y" in _check(gh, set={"r": 6})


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


@pytest.mark.parametrize(("call", "output"), [("floor", 1), ("ceil", 2), ("round", 0)])
def test_floor_and_ceil_are_not_plain_rounding(gh, call, output) -> None:
    rook = FakeRook()
    _build(gh, rook, f"x = Slider(5.5, 0.0, 10.0)\ny = {call}(x)\nz = y + 1\n")
    assert any(f".O{output}>" in flow for flow in rook.edits[0]["connect"])
    assert len(_by_nick(rook, "Round").Params.Output[output].Recipients) == 1


def test_a_panel_shows_what_it_is_given(gh) -> None:
    rook = FakeRook()
    assert _build(gh, rook, "i = Series(0, 1, 5)\nshow = Panel(i)\n").startswith("BUILT 5 of 5 components, 4 wires.")
    assert len(_by_nick(rook, "Series").Params.Output[0].Recipients) == 1


@pytest.mark.parametrize(
    ("program", "says"),
    [
        ("x = Slider(1, 0, 5)\nt = Toggle(x)\n", "Toggle(True)"),
        ('t = Toggle("False")\n', "Toggle(True)"),
        ("x = Slider(1, 0, 5)\np = Panel(x, x)\n", "Panel(value)"),
        ("p = Panel(1, missing)\n", "Panel(value)"),
        ("a = Slider(1, 0, 10, missing)\n", "Slider(value, min, max"),
        ("a = Slider(1, 0, 10, step=2)\n", "Slider(value, min, max"),
        ("a = Slider(1, 0, 10, value=2)\n", "Slider(value, min, max"),
        ("a = Slider(1, 0, 10, name=missing)\n", "Slider(value, min, max"),
        ("x = Merge(1, 2, typo=3)\n", "typo"),
        ("a = Toggle(does_not_exist=True)\n", "Toggle(True)"),
        ("a = Series(0, 1, 5, S=2)\n", "twice"),
        ("a = (0, 0, 0)\nb = (1, 0, 0)\np = PolyLine([a, b, a])\n", "only one wire"),
    ],
)
def test_what_grasshopper_cannot_do_is_refused_and_not_quietly_changed(gh, program, says) -> None:
    rook = FakeRook()
    report = _build(gh, rook, program)
    assert report.startswith("NOT BUILT, the canvas is unchanged") and says in report
    assert rook.edits == []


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
        ([Goo("GH_Mesh", types.SimpleNamespace(IsClosed=True, IsSolid=False, area=1.0))] * 2, ["closed solids 0 of 2"]),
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


def test_one_value_that_cannot_be_read_does_not_hide_the_rest(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    _by_nick(rook, "Series").Params.Output[0].VolatileData.items = [Goo("GH_Brep", None)]
    report = _check(gh)
    assert report.startswith("0 errors") and "could not be read" in report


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
