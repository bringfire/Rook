"""The box the command observer records for what a command created."""

from __future__ import annotations

import pytest

from rook.learning.command_observer import combined_bbox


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
