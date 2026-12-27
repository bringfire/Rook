"""The packaged `gh` skill: build Grasshopper definitions from a short text program."""

from __future__ import annotations

import asyncio
import importlib.util
import json
import re
import sys
import tomllib
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[2]
SKILL_ROOT = ROOT / "installer" / "agent-assets" / "prime-skills" / "gh"


def _component(name, category, inputs, outputs=("R",)):
    port = lambda n: {"name": n, "nickName": n, "typeName": "Number", "access": "item", "optional": False, "default": None}
    return name, category, [port(n) for n in inputs], [port(n) for n in outputs]


COMPONENTS = [
    _component("Series", "Sets", "SNC", "S"),
    _component("Addition", "Maths", "AB"),
]


class FakeRook:
    """Answers the few Rook calls the skill makes; `bottom` is where the user's own work ends."""

    def __init__(self, bottom=None, crash=False):
        self.bottom, self.crash = bottom, crash
        self.edits, self.removed = [], []

    async def __call__(self, name, args):
        if name == "gh_snapshot":
            return {"success": True, "data": {"epoch": 1}}
        if name == "gh_edit":
            self.edits.append(args)
            ids = {c["temp_id"]: f"id-{len(self.edits)}-{c['temp_id']}" for c in args["create"]}
            return {"success": True, "data": {"edit_summary": {"instance_guids": ids}}}
        assert name == "rhino_execute"
        code = args["code"]
        if "ObjectProxies" in code:
            answer = [
                {"name": n, "category": c, "subCategory": "", "guid": n, "description": n}
                for n, c, _, _ in COMPONENTS
            ]
        elif "EmitObject" in code:
            answer = {n: {"i": i, "o": o} for n, _, i, o in COMPONENTS}
        elif self.crash:
            return {"success": False, "error": "no canvas"}
        else:
            job = json.loads(re.search(r"json\.loads\(r'''(.*?)'''\)", code, re.S).group(1))
            self.removed += job.get("remove", [])
            answer = {"nodes": {n: {} for n in job["nodes"]}, "canvas_objects": len(job["nodes"])}
            if job.get("place"):
                answer = {"bottom": self.bottom}
        return {"success": True, "data": {"output": "GHJSON" + json.dumps(answer)}}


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


def test_an_empty_canvas_is_built_from_the_top(gh) -> None:
    rook = FakeRook(bottom=None)
    assert _build(gh, rook).startswith("BUILT 4 of 4")
    assert min(c["pos"][1] for c in rook.edits[0]["create"]) == 60


def test_a_build_goes_below_what_the_user_already_has(gh) -> None:
    rook = FakeRook(bottom=812.4)
    assert _build(gh, rook).startswith("BUILT 4 of 4")
    assert min(c["pos"][1] for c in rook.edits[0]["create"]) > 812.4


def test_a_second_build_removes_only_the_first_one(gh) -> None:
    rook = FakeRook()
    _build(gh, rook)
    assert rook.removed == []
    _build(gh, rook)
    assert sorted(rook.removed) == [f"id-1-T{n}" for n in range(1, 5)]


def test_no_open_canvas_is_named_and_nothing_is_sent(gh) -> None:
    rook = FakeRook(crash=True)
    report = _build(gh, rook)
    assert report.startswith("NOT BUILT")
    assert "gh_document_new" in report
    assert rook.edits == []


def test_a_program_with_a_mistake_never_touches_the_canvas(gh) -> None:
    rook = FakeRook()
    report = _build(gh, rook, "i = Serie(0, 1, 5)\nfor x in i:\n    y = x\n")
    assert report.startswith("NOT BUILT, the canvas is unchanged")
    assert "line 1" in report and "Series" in report and "line 2" in report
    assert rook.edits == [] and rook.removed == []
