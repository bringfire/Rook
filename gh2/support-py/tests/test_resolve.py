"""Tests of rook_gh2_support.resolve.predict_provider. They need no local fixture: the cases are in
gh2/contracts/prediction-cases.json, drawn from step 1a's probe records."""
import json
import os
import sys

import pytest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
CASES_PATH = os.path.join(os.path.dirname(os.path.dirname(HERE)), "contracts", "prediction-cases.json")
with open(CASES_PATH, encoding="utf-8") as fh:
    CASES = json.load(fh)["cases"]


def exists_among(paths):
    known = {p.lower() for p in paths}
    return lambda p: p.lower() in known


@pytest.mark.parametrize("case", CASES, ids=[c["id"] for c in CASES])
def test_case_gives_the_recorded_candidate_and_basis(case):
    from rook_gh2_support.resolve import predict_provider
    got = predict_provider(case["slot"], case["context"], exists_among(case["existing"]))
    assert got["candidate"] == case["expect"]["candidate"]
    assert got["basis"] == case["expect"]["basis"]
    assert isinstance(got["witness"], str) and got["witness"]


@pytest.mark.parametrize("case", [c for c in CASES if c["corroborated"] and c["received"] is not None], ids=lambda c: c["id"])
def test_the_candidate_is_the_file_whose_value_the_consumer_received(case):
    """The independent observation: GH2's consumer held `received`; `published` says which file published that value."""
    from rook_gh2_support.resolve import predict_provider
    got = predict_provider(case["slot"], case["context"], exists_among(case["existing"]))
    publishers = [p for p, v in case["published"].items() if v == case["received"]]
    assert len(publishers) == 1, "the case must bind the received value to exactly one file"
    assert got["candidate"] == publishers[0]


def test_a_case_that_received_nothing_predicts_no_file():
    from rook_gh2_support.resolve import predict_provider
    for case in CASES:
        if case["corroborated"] and case["received"] is None:
            got = predict_provider(case["slot"], case["context"], exists_among(case["existing"]))
            assert got["candidate"] is None, case["id"]
            assert got["basis"] in ("none", "unknown"), case["id"]


def test_relative_form_is_joined_to_the_consumer_directory_not_the_current_directory():
    from rook_gh2_support.resolve import predict_provider
    slot = {"absolute": None, "relative": {"folders": ["..", "shared"], "file": "p", "extension": ".ghz"}}
    asked = []

    def exists(p):
        asked.append(p)
        return p == "C:\\proj\\shared\\p.ghz"
    got = predict_provider(slot, {"kind": "file", "directory": "C:\\proj\\models"}, exists)
    assert got == {"candidate": "C:\\proj\\shared\\p.ghz", "basis": "relative", "witness": got["witness"]}
    assert asked == ["C:\\proj\\shared\\p.ghz"]


def test_an_absolute_form_that_does_not_exist_in_an_inner_document_is_unknown_not_none():
    from rook_gh2_support.resolve import predict_provider
    slot = {"absolute": {"folders": ["C:", "w"], "file": "p", "extension": ".ghz"}, "relative": {"folders": ["."], "file": "p", "extension": ".ghz"}}
    for kind in ("inner-document", "no-path"):
        got = predict_provider(slot, {"kind": kind}, lambda p: False)
        assert (got["candidate"], got["basis"]) == (None, "unknown")


def test_a_slot_with_neither_form_is_none_everywhere():
    from rook_gh2_support.resolve import predict_provider
    for ctx in ({"kind": "file", "directory": "C:\\w"}, {"kind": "inner-document"}, {"kind": "no-path"}):
        got = predict_provider({"absolute": None, "relative": None}, ctx, lambda p: True)
        assert (got["candidate"], got["basis"]) == (None, "none")


def test_an_unknown_context_kind_is_an_error_not_a_guess():
    from rook_gh2_support.resolve import predict_provider
    with pytest.raises(ValueError):
        predict_provider({"absolute": None, "relative": None}, {"kind": "somewhere"}, lambda p: True)


def test_exists_is_only_asked_about_candidates_never_called_on_the_file_system():
    """predict_provider touches nothing itself: every existence answer comes from the callable it is given."""
    import rook_gh2_support.resolve as r
    src = open(r.__file__, encoding="utf-8").read()
    assert "os.path.exists" not in src and "open(" not in src and "import os" not in src


def test_unc_share_root_preserved_and_clamped_across_parent_segments():
    from rook_gh2_support.resolve import materialize_slot
    slot = {
        "relative": {"folders": ["..", "..", "..", "shared"], "file": "p", "extension": ".ghz"},
        "absolute": {"folders": ["\\\\server", "share", "dir", "..", "..", "..", "abs"], "file": "q", "extension": ".ghz"},
    }
    got = materialize_slot(slot, {"kind": "file", "directory": "\\\\server\\share\\proj\\models"})
    assert got == {
        "relative": "\\\\server\\share\\shared\\p.ghz",
        "absolute": "\\\\server\\share\\abs\\q.ghz",
        "context": "file",
    }

    for unc_folders in (
        ["\\\\server\\share\\sub", "..", ".."],
        ["", "", "server", "share", "sub", "..", ".."],
        ["\\", "server", "share", "sub", "..", ".."],
    ):
        g2 = materialize_slot({"relative": None, "absolute": {"folders": unc_folders, "file": "x", "extension": ".ghz"}},
                              {"kind": "no-path"})
        assert g2["absolute"] == "\\\\server\\share\\x.ghz"


def test_drive_root_clamped_on_parent_traversal():
    from rook_gh2_support.resolve import materialize_slot
    slot = {
        "relative": {"folders": ["..", "..", "..", "lib"], "file": "r", "extension": ".ghz"},
        "absolute": {"folders": ["C:", "a", "..", "..", "..", "b"], "file": "s", "extension": ".ghz"},
    }
    got = materialize_slot(slot, {"kind": "file", "directory": "C:\\proj"})
    assert got == {
        "relative": "C:\\lib\\r.ghz",
        "absolute": "C:\\b\\s.ghz",
        "context": "file",
    }

    embedded = materialize_slot(
        {
            "relative": {"folders": ["sub\\leaf", ".."], "file": "r", "extension": ".ghz"},
            "absolute": {"folders": ["C:\\", "..", "a"], "file": "s", "extension": ".ghz"},
        },
        {"kind": "file", "directory": "C:\\proj"},
    )
    assert embedded == {
        "relative": "C:\\proj\\sub\\r.ghz",
        "absolute": "C:\\a\\s.ghz",
        "context": "file",
    }
