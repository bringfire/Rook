"""Tests of rook_gh2_support.budget transitive admission budget and cycle stopping."""

import os
import sys

import pytest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))

from rook_gh2_support.budget import AdmissionBudget, check_transitive_budget  # noqa: E402


def test_admits_until_file_byte_or_work_limit_without_mutating_on_refusal():
    budget = AdmissionBudget(max_files=2, max_bytes=100, max_work=50)
    assert budget.admit(r"C:\trusted\a.ghz", file_bytes=60, work=20) == {
        "admitted": True, "already_visited": False, "reason": "admitted",
        "files": 1, "bytes": 60, "work": 20,
    }

    # Byte limit exceeded leaves totals unchanged
    assert budget.admit(r"C:\trusted\too_big.ghz", file_bytes=41, work=5) == {
        "admitted": False, "already_visited": False, "reason": "byte-limit-exceeded",
        "files": 1, "bytes": 60, "work": 20,
    }

    # Work limit exceeded leaves totals unchanged
    assert budget.admit(r"C:\trusted\too_busy.ghz", file_bytes=10, work=31) == {
        "admitted": False, "already_visited": False, "reason": "work-limit-exceeded",
        "files": 1, "bytes": 60, "work": 20,
    }

    # Second distinct file within remaining byte/work budget succeeds
    assert budget.admit(r"C:\trusted\b.ghz", file_bytes=40, work=30) == {
        "admitted": True, "already_visited": False, "reason": "admitted",
        "files": 2, "bytes": 100, "work": 50,
    }

    # Third distinct file hits file limit
    assert budget.admit(r"C:\trusted\c.ghz", file_bytes=0, work=0) == {
        "admitted": False, "already_visited": False, "reason": "file-limit-exceeded",
        "files": 2, "bytes": 100, "work": 50,
    }


def test_cycle_stopping_treats_already_visited_as_zero_cost():
    budget = AdmissionBudget(max_files=10, max_bytes=100, max_work=100)
    assert budget.admit(r"C:\Trusted\Sub\File.ghz", 10, 10)["reason"] == "admitted"
    # Same path differing only in drive/UNC volume case and slash style counts as visited.
    again = budget.admit("c:/Trusted/Sub/File.ghz", 999, 999)
    assert again == {
        "admitted": True, "already_visited": True, "reason": "already-visited",
        "files": 1, "bytes": 10, "work": 10,
    }
    # Distinct case in a non-volume segment stays distinct (case-sensitive NTFS directory safe).
    distinct = budget.admit(r"C:\Trusted\Sub\file.ghz", 5, 5)
    assert distinct == {
        "admitted": True, "already_visited": False, "reason": "admitted",
        "files": 2, "bytes": 15, "work": 15,
    }


def test_negative_limits_or_inputs_raise_value_error():
    with pytest.raises(ValueError):
        AdmissionBudget(-1, 10, 10)
    with pytest.raises(ValueError):
        AdmissionBudget(True, 10, 10)
    b = AdmissionBudget(2, 10, 10)
    with pytest.raises(ValueError):
        b.admit(r"C:\a.ghz", file_bytes=-1)
    with pytest.raises(ValueError):
        b.admit(r"   ")


def test_check_transitive_budget_summary():
    ok = check_transitive_budget(
        [(r"C:\a.ghz", 5, 2), ("c:/a.ghz", 5, 2), (r"C:\b.ghz", 5, 3)],
        max_files=2, max_bytes=10, max_work=5,
    )
    assert ok["admitted"] is True
    assert (ok["files"], ok["bytes"], ok["work"]) == (2, 10, 5)

    stopped = check_transitive_budget(
        [{"path": r"C:\a.ghz", "bytes": 5, "work": 2}, {"path": r"C:\b.ghz", "bytes": 6, "work": 1}],
        max_files=3, max_bytes=10, max_work=10,
    )
    assert stopped["admitted"] is False
    assert stopped["reason"] == "byte-limit-exceeded"
    assert stopped["stopped_at"] == r"C:\b.ghz"
