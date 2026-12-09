"""The serialiser: canonical-form.md section 1, and the `json` canonical vectors."""

import json

import pytest

from conftest import bundle_index, bundle_root, load_json, needs_bundle, SKIP_REASON
from rook_gh2_reader import _canon


def test_members_are_sorted_by_utf16_code_units():
    # U+10000 is the units d800 dc00 and sorts before U+FF5E although its code point is larger.
    value = {"～": 1, "\U00010000": 2}
    assert _canon.dumps(value) == b'{"\xf0\x90\x80\x80":2,"\xef\xbd\x9e":1}'


def test_rfc_sorting_sample():
    value = {
        "€": "Euro Sign",
        "\r": "Carriage Return",
        "דּ": "Hebrew Letter Dalet With Dagesh",
        "1": "One",
        "\U0001f600": "Emoji: Grinning Face",
        "\u0080": "Control",
        "ö": "Latin Small Letter O With Diaeresis",
    }
    text = _canon.dumps(value).decode("utf-8")
    keys = [k for k in json.loads(text)]
    assert keys == ["\r", "1", "\u0080", "ö", "€", "\U0001f600", "דּ"]


def test_string_escapes():
    value = {"t": "a\u0000b\b\t\n\f\r\u001f\u007f /\"\\"}
    assert _canon.dumps(value) == (
        b'{"t":"a\\u0000b\\b\\t\\n\\f\\r\\u001f\x7f\xc2\xa0/\\"\\\\"}'
    )


def test_integers_and_literals():
    value = {"zero": 0, "neg": -1, "big": 9007199254740991, "min32": -2147483648,
             "l": [None, True, False], "e": [], "o": {}}
    assert _canon.dumps(value) == (
        b'{"big":9007199254740991,"e":[],"l":[null,true,false],"min32":-2147483648,"neg":-1,"o":{},"zero":0}'
    )


def test_a_result_never_holds_a_non_integer_number():
    with pytest.raises(TypeError):
        _canon.dumps({"x": 1.5})
    with pytest.raises(TypeError):
        _canon.dumps({"x": 2.0})


def test_no_whitespace_and_no_trailing_newline():
    out = _canon.dumps({"a": [1, 2], "b": {"c": "d"}})
    assert out == b'{"a":[1,2],"b":{"c":"d"}}'


def test_jstr_is_the_string_form():
    assert _canon.jstr('a"b') == '"a\\"b"'
    assert _canon.jstr("") == '""'


def _json_vectors():
    if bundle_root() is None:
        return [pytest.param(None, id="needs-bundle", marks=pytest.mark.skip(reason=SKIP_REASON))]
    vectors = load_json("contract", "canonical-vectors.json")
    return [pytest.param(v, id=v["id"]) for v in vectors if v["kind"] == "json"]


@pytest.mark.parametrize("vector", _json_vectors())
def test_json_vectors(vector):
    value = json.loads(vector["input"])
    out = _canon.dumps(value)
    assert out == bytes.fromhex(vector["canonical_utf8_hex"])
    assert out.decode("utf-8") == vector["canonical_text"]


@needs_bundle
def test_vector_kinds_are_the_three_known():
    vectors = load_json("contract", "canonical-vectors.json")
    assert {v["kind"] for v in vectors} == {"json", "value", "digest"}
