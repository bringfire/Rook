"""The box the command observer records for what a command created."""

from __future__ import annotations

from pathlib import Path

import pytest

from rook.learning.command_observer import CommandObserver, combined_bbox


def _obj(lo, hi, **extra):
    return {"id": "x", "bbox": {"min": lo, "max": hi}, "bboxMethod": "tight_geometry", **extra}


def test_the_box_covers_every_created_object() -> None:
    assert combined_bbox([_obj([0, 0, 0], [1, 1, 1]), _obj([5, -2, 0], [6, 0, 3])], 2) == {
        "min": [0, -2, 0],
        "max": [6, 1, 3],
    }


def test_an_object_without_a_box_does_not_hide_the_others() -> None:
    first = {"id": "a", "bbox": None, "bboxMethod": "unavailable"}
    assert combined_bbox([first, _obj([0, 0, 0], [1, 1, 1])], 2) == {
        "min": [0, 0, 0],
        "max": [1, 1, 1],
        "unmeasuredCount": 1,
    }


def test_objects_that_were_not_listed_are_counted() -> None:
    assert combined_bbox([_obj([0, 0, 0], [1, 1, 1])], 3)["unmeasuredCount"] == 2


@pytest.mark.parametrize("method", ["loose_block", "loose_fallback", "incomplete"])
def test_a_box_that_is_not_exact_is_stated(method) -> None:
    box = combined_bbox([_obj([0, 0, 0], [1, 1, 1], bboxMethod=method)], 1)
    assert box["inexactMethods"] == [method]


def test_no_box_at_all() -> None:
    assert combined_bbox([{"id": "a", "bbox": None}], 1) is None
    assert combined_bbox([], 1) is None


class _Rhino:
    """The routes the observer calls: /document counts every object, /objects and
    the ids of /command leave hidden ones out."""

    def __init__(self, existing: list[dict], created: list[dict], hidden: int = 0, deleted: int = 0) -> None:
        self.listed, self.created, self.hidden = list(existing), created, 0
        self.newly_hidden, self.deleted = hidden, deleted

    async def get(self, url, params=None):
        if url.endswith("/document"):
            return _Response({"objectCount": len(self.listed) + self.hidden})
        return _Response({"objects": self.listed[: params["limit"]]})

    async def post(self, url, json=None):
        if not url.endswith("/command") or json["command"] == "_Cancel":
            return _Response({"output": "", "objectIds": []})
        kept = self.listed[: len(self.listed) - self.deleted]
        self.listed, self.hidden = self.created + kept, self.newly_hidden
        return _Response({"objectIds": sorted(obj["id"] for obj in self.created)})


class _Response:
    status_code = 200

    def __init__(self, data: dict) -> None:
        self.data = data

    def json(self) -> dict:
        return {"success": True, "data": self.data}


def _named(name: str, x: float) -> dict:
    return _obj([x, 0, 0], [x + 1, 1, 1], id=name, type="Brep")


def test_an_object_that_was_only_hidden_is_not_a_new_one() -> None:
    native = Path(__file__).resolve().parents[2] / "src" / "RookNative"
    source = (native / "Infrastructure" / "ObjectDiffTracker.h").read_text(encoding="utf-8")
    source = " ".join(source.split())
    before, after = source.split("GetNewObjects()", 1)
    # /command returns these ids, and showing an object does not create it.
    assert "CaptureIds(m_before, CRhinoObjectIterator::undeleted_objects, true);" in before
    # What counts as new now is what it always was.
    assert "CaptureIds(after, CRhinoObjectIterator::normal_or_locked_objects, false);" in after
    assert "it.IncludeLights(includeLights);" in after


async def _observe(rhino: _Rhino):
    observer = CommandObserver(rhino, base_url="http://rhino")
    return (await observer.execute_and_observe("_-Import x.3dm")).result


@pytest.mark.asyncio
async def test_an_old_object_does_not_stand_in_for_a_hidden_new_one() -> None:
    result = await _observe(_Rhino([_named("old", 1000)], [_named("new", 0)], hidden=1))
    assert result.object_ids == ["new"]
    assert result.object_types == ["Brep"]
    assert result.objects_created == 2
    assert result.bbox == {"min": [0, 0, 0], "max": [1, 1, 1], "unmeasuredCount": 1}


@pytest.mark.asyncio
async def test_a_command_that_also_deletes_still_reports_what_it_created() -> None:
    result = await _observe(_Rhino([_named("old", 1000), _named("gone", 5)], [_named("new", 0)], deleted=1))
    assert result.object_ids == ["new"]
    assert result.objects_created == 1
    assert result.bbox == {"min": [0, 0, 0], "max": [1, 1, 1]}


@pytest.mark.asyncio
async def test_showing_an_old_object_creates_nothing() -> None:
    class Shows(_Rhino):
        async def post(self, url, json=None):
            if json["command"] != "_Cancel":  # Now listed, and counted before
                self.listed, self.hidden = [_named("old", 1000), *self.listed], 0
            return _Response({"objectIds": []})

    rhino = Shows([_named("other", 0)], [])
    rhino.hidden = 1
    result = await _observe(rhino)
    assert (result.objects_created, result.object_ids, result.bbox) == (0, [], None)
