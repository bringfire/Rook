"""The refusal type and its closed list of codes."""

import re

from conftest import load_json, needs_bundle
from rook_gh2_reader import Refusal
from rook_gh2_reader import _refusal


def test_refusal_carries_code_and_cause():
    r = _refusal.refusal("zip_unsupported_feature", index=-1, feature="zip64")
    assert isinstance(r, Refusal)
    assert isinstance(r, Exception)
    assert r.code == "zip_unsupported_feature"
    assert r.cause == "entry -1 uses a zip feature Grasshopper 2 files do not use: zip64"


def test_a_parameter_taken_from_the_file_is_not_expanded_again():
    r = _refusal.refusal("examined_field_unexpected", field="obj | {index}{doc}", index=0, doc="")
    assert r.cause.endswith(": obj | {index}{doc}")
    assert r.cause.startswith("object 0 of document  stores")
    r = _refusal.refusal("examined_field_unexpected", index=7, doc="{field}", field="x")
    assert r.cause == "object 7 of document {field} stores a field its type is not known to store: x"


def test_every_template_names_only_its_own_parameters():
    for code, template in _refusal.TEMPLATES.items():
        assert re.fullmatch(r"[a-z0-9_]+", code)
        assert template


@needs_bundle
def test_templates_are_the_contracts():
    contract = load_json("contract", "refusal-codes.json")
    expected = {c["code"]: c["cause_template"] for c in contract["codes"]}
    assert _refusal.TEMPLATES == expected
    assert list(_refusal.TEMPLATES) == [c["code"] for c in contract["codes"]]
    for c in contract["codes"]:
        assert sorted(re.findall(r"\{([a-z_]+)\}", c["cause_template"])) == sorted(c["parameters"])
