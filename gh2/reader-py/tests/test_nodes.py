"""Node trees: layout (description 3.1-3.5), the order of checks (3.6), values and the tree form."""

import hashlib
import json

import pytest

import helpers as h
from conftest import bundle_root, load_json, SKIP_REASON
from rook_gh2_reader import Refusal, _canon, _limits, _nodes


def lim(**changes):
    return _limits.Limits(h.limits(**changes))


def parse(data, totals=None, **changes):
    return _nodes.parse_tree(data, lim(**changes), totals or _nodes.Totals())


def refused(data, **changes):
    with pytest.raises(Refusal) as info:
        parse(data, **changes)
    return info.value.code


def node_json(data, **changes):
    tree = parse(data, **changes)
    return json.loads("".join(_nodes.node_chunks(tree)))


# --- layout -----------------------------------------------------------------

def test_a_node_with_an_item_and_children():
    data = h.node("Document", [h.boolean("ViewportDragging", False)],
                  [h.node("Backup"), h.node("Display", [h.int32("n", 70000)])])
    assert node_json(data) == {
        "index": -1, "name": "Document",
        "items": [{"array": False, "index": -1, "name": "ViewportDragging", "type": "Boolean", "value": False}],
        "nodes": [
            {"index": -1, "items": [], "name": "Backup", "nodes": []},
            {"index": -1, "name": "Display", "nodes": [],
             "items": [{"array": False, "index": -1, "name": "n", "type": "Integer32", "value": 70000}]},
        ],
    }


def test_the_tree_text_is_canonical():
    data = h.node("D", [h.string("s", 'q"\n'), h.int32("z", -1, index=3)], [h.node("c", index=0)])
    tree = parse(data)
    text = "".join(_nodes.node_chunks(tree))
    assert text == _canon.text(json.loads(text))
    assert text == (
        '{"index":-1,"items":[{"array":false,"index":-1,"name":"s","type":"String","value":"q\\"\\n"},'
        '{"array":false,"index":3,"name":"z","type":"Integer32","value":-1}],"name":"D",'
        '"nodes":[{"index":0,"items":[],"name":"c","nodes":[]}]}'
    )


def test_counts():
    totals = _nodes.Totals()
    data = h.node("D", [h.int32("a", 1), h.array("b", h.INT32, [h.i32(1), h.i32(2), h.i32(3)])],
                  [h.node("c", [h.boolean("x", True)]), h.node("d")])
    tree = parse(data, totals)
    assert (totals.nodes, totals.items, totals.elements) == (3, 3, 3)
    assert tree.count == 3
    assert list(_nodes.iter_children(tree, 0)) == [1, 2]
    assert _nodes.node_name(tree, 1) == b"c"
    assert tree.subtree_counts(0) == (3, 3, 3, len(data))
    assert tree.subtree_counts(1)[:3] == (1, 1, 0)
    assert [(n, i, c) for n, i, c, _ in _nodes.iter_items(tree, 0)] == [(b"a", -1, 4), (b"b", -1, -4)]


def test_totals_run_across_entries():
    totals = _nodes.Totals()
    parse(h.node("A", [h.int32("a", 1)]), totals)
    parse(h.node("B", [h.int32("a", 1)], [h.node("c")]), totals)
    assert (totals.nodes, totals.items) == (3, 2)
    with pytest.raises(Refusal) as info:
        _nodes.parse_tree(h.node("C", [], [h.node("c")]), lim(total_nodes=4), totals)
    assert info.value.code == "tree_too_many_nodes"


def test_non_minimal_length_is_read_as_the_number_it_spells():
    data = h.node("D", [h.text("ab")[:0] + b"\x82\x80\x00" + b"ab" + h.i32(-1) + h.i32(1) + b"\x01"])
    assert node_json(data)["items"][0]["name"] == "ab"


def test_five_byte_length():
    # 2**28 spelt in five bytes: over the default string limit; under a larger one, over the bytes that remain.
    data = b"\x02" + b"\x80\x80\x80\x80\x01"
    assert refused(data) == "string_too_long"
    assert refused(data, string_bytes=2 ** 28) == "count_out_of_range"
    assert refused(b"\x02\x80\x80\x80\x80\x08") == "tree_malformed"
    assert refused(b"\x02\x82\x80\x80\x80\x80\x00") == "tree_malformed"
    assert refused(b"\x02\x80\x80\x80\x80") == "tree_truncated"
    assert refused(b"\x02\x80\x80\x80\x80\x07", string_bytes=2 ** 31) == "count_out_of_range"
    assert refused(b"\x02\x80\x80\x80\x80\x07") == "string_too_long"


# --- order of checks (3.6) --------------------------------------------------

def test_depth_is_checked_before_any_byte_of_the_node():
    assert refused(b"", node_depth=0) == "tree_too_deep"
    assert refused(b"") == "tree_truncated"
    deep = h.node("a", [], [h.node("b", [], [h.node("c")])])
    assert refused(deep, node_depth=2) == "tree_too_deep"
    assert parse(deep, node_depth=3).count == 3
    # the parent's items are read before the child is refused
    bad_item_first = h.node("a", [h.item("x", 3, b"")], [h.node("b")])
    assert refused(bad_item_first, node_depth=1) == "value_type_unsupported"


def test_node_header_checks():
    assert refused(b"\x01") == "tree_malformed"
    assert refused(b"\x02") == "tree_truncated"
    assert refused(b"\x02\x01") == "count_out_of_range"
    assert refused(b"\x02\x01a\xff\xff") == "tree_truncated"
    assert refused(h.node("a", index=-2)) == "tree_malformed"
    assert refused(b"\x02\x01a" + h.i32(-1)) == "tree_truncated"
    assert refused(h.node("a", flag=1)) == "tree_malformed"
    assert refused(b"\x02\x01a" + h.i32(-1) + b"\x00" + b"\x00\x00") == "tree_truncated"
    assert refused(h.node("a")[:-1]) == "tree_truncated"


def test_item_count_checks_in_order():
    assert refused(h.node("a", n_items=-1)) == "tree_malformed"
    # over the total and over the bytes that remain: the limit comes first
    assert refused(h.node("a", n_items=11), total_items=10) == "tree_too_many_items"
    assert refused(h.node("a", n_items=11)) == "count_out_of_range"
    # the item count is judged before the child count is read
    assert refused(h.node("a", n_items=11, n_children=-1)) == "count_out_of_range"
    # four bytes remain after the item count (the child count): a count of 4 fits, 5 does not
    assert refused(h.node("a", n_items=5)) == "count_out_of_range"
    assert refused(h.node("a", n_items=4)) == "tree_truncated"


def test_child_count_checks_in_order():
    assert refused(h.node("a", n_children=-1)) == "tree_malformed"
    assert refused(h.node("a", n_children=5), total_nodes=5) == "tree_too_many_nodes"
    assert refused(h.node("a", n_children=5), total_nodes=6) == "count_out_of_range"
    assert refused(h.node("a", n_children=1)) == "count_out_of_range"
    assert refused(h.node("a", [], [b"\x02"], n_children=1)) == "tree_truncated"
    # the root counts as one node
    assert refused(h.node("a"), total_nodes=0) == "tree_too_many_nodes"
    assert parse(h.node("a"), total_nodes=1).count == 1


def test_text_checks_in_order():
    name = b"\x05ab"   # declares 5, 2 remain
    assert refused(b"\x02" + name, string_bytes=4) == "string_too_long"
    assert refused(b"\x02" + name, string_bytes=5) == "count_out_of_range"
    assert refused(h.node(b"\xff\xfe")) == "string_not_utf8"
    assert refused(h.node(b"\xed\xa0\x80")) == "string_not_utf8"      # a surrogate
    assert refused(h.node(b"\xc0\x80")) == "string_not_utf8"          # an overlong form
    assert parse(h.node("nég 名")).count == 1
    assert refused(h.node("abc"), string_bytes=2) == "string_too_long"
    assert parse(h.node("abc"), string_bytes=3).count == 1


def test_sibling_order():
    assert refused(h.node("r", [], [h.node("b"), h.node("a")])) == "tree_malformed"
    assert refused(h.node("r", [], [h.node("a"), h.node("a")])) == "duplicate_name_index"
    assert refused(h.node("r", [], [h.node("a", index=1), h.node("a", index=0)])) == "tree_malformed"
    assert refused(h.node("r", [], [h.node("a", index=1), h.node("a", index=1)])) == "duplicate_name_index"
    assert parse(h.node("r", [], [h.node("a"), h.node("a", index=0), h.node("ab"), h.node("b")])).count == 5
    # bytes, not UTF-16 units: U+FF5E (ef bd 9e) sorts before U+10000 (f0 90 80 80)
    assert parse(h.node("r", [], [h.node("～"), h.node("\U00010000")])).count == 3
    assert refused(h.node("r", [], [h.node("\U00010000"), h.node("～")])) == "tree_malformed"
    # the comparison is made when the index is read, before the flag
    assert refused(h.node("r", [], [h.node("b"), h.node("a", flag=9)])) == "tree_malformed"
    assert refused(h.node("r", [], [h.node("a"), h.node("a", flag=9)])) == "duplicate_name_index"
    # cousins are not compared
    assert parse(h.node("r", [], [h.node("a", [], [h.node("z")]), h.node("b", [], [h.node("a")])])).count == 5


def test_item_order():
    assert refused(h.node("r", [h.int32("b", 1), h.int32("a", 1)])) == "tree_malformed"
    assert refused(h.node("r", [h.int32("a", 1), h.int32("a", 1)])) == "duplicate_name_index"
    assert refused(h.node("r", [h.int32("a", 1, index=2), h.int32("a", 1, index=1)])) == "tree_malformed"
    assert refused(h.node("r", [h.int32("a", 1, index=-2)])) == "tree_malformed"
    # name and index are judged before the type code
    assert refused(h.node("r", [h.int32("a", 1), h.item("a", 3, b"")])) == "duplicate_name_index"
    assert refused(h.node("r", [h.int32("b", 1), h.item("a", 3, b"")])) == "tree_malformed"
    assert refused(h.node("r", [h.int32("a", 1), h.item("b", 3, b"")])) == "value_type_unsupported"
    # an item and a child may share name and index
    assert parse(h.node("r", [h.int32("a", 1)], [h.node("a")])).count == 2


@pytest.mark.parametrize("code", [0, 3, 8, 16, 32, 256, 32768, 131072, 5, -8, -64, -2048, -4096,
                                  -8192, -65536, -3, 2 ** 31 - 1, -2 ** 31])
def test_unsupported_codes(code):
    data = h.node("r", [h.item("x", code, h.i32(0))])
    with pytest.raises(Refusal) as info:
        parse(data)
    assert info.value.code == "value_type_unsupported"
    assert ("value type %d at offset" % code) in info.value.cause


def test_fixed_values():
    assert refused(h.node("r", [h.item("x", h.BOOLEAN, b"\x02")])) == "tree_malformed"
    assert refused(h.node("r", [h.item("x", h.BOOLEAN, b"")])) == "tree_truncated"
    assert refused(h.node("r", [h.item("x", h.INT32, b"\x00\x00")])) == "tree_truncated"
    assert refused(h.node("r", [h.item("x", h.VERSION, h.i32(1) + h.i32(-1) + h.i32(0) + h.i32(0))])) == "tree_malformed"
    assert refused(h.node("r", [h.item("x", h.VERSION, h.i32(1) * 3)])) == "tree_truncated"
    for code, size in [(h.BYTE, 1), (h.DATETIME, 8), (h.GUID, 16), (h.FLOAT32, 4), (h.FLOAT64, 8),
                       (h.DECIMAL, 16), (h.COMPLEX, 16), (h.VERSION, 16)]:
        assert parse(h.node("r", [h.item("x", code, b"\x00" * size)])).count == 1
        assert refused(h.node("r", [h.item("x", code, b"\x00" * (size - 1))])) == "tree_truncated"
    # a not-a-number is a stored value like any other
    assert parse(h.node("r", [h.item("x", h.FLOAT64, b"\xff" * 8)])).count == 1


def test_array_checks_in_order():
    def arr(count, body=b"", code=h.INT32):
        return h.node("r", [h.item("x", -code, h.i32(count) + body)])
    assert refused(arr(-1)) == "tree_malformed"
    assert refused(arr(5), array_elements=4) == "array_too_long"
    assert refused(arr(5)) == "count_out_of_range"
    # the count fits the bytes that remain, the elements do not
    assert refused(arr(4, b"\x00" * 7)) == "tree_truncated"
    assert parse(arr(4, b"\x00" * 16), array_elements=4).count == 1
    assert refused(h.node("r", [h.item("x", -h.INT32, b"\x01\x00")])) == "tree_truncated"
    assert refused(arr(2, b"\x00\x02", code=h.BOOLEAN)) == "tree_malformed"
    assert parse(arr(2, b"\x00\x01", code=h.BOOLEAN)).count == 1
    assert parse(arr(0)).count == 1
    strings = h.node("r", [h.array("x", h.STRING, [h.text("a"), h.text("é")])])
    assert node_json(strings)["items"][0]["value"] == ["a", "é"]
    assert refused(h.node("r", [h.array("x", h.STRING, [h.text("a"), b"\x02\xff\xfe"])])) == "string_not_utf8"
    # two bytes remain after the count: a count of 3 cannot fit, a count of 2 can but its second text is missing
    assert refused(h.node("r", [h.array("x", h.STRING, [h.text("a")], count=3)])) == "count_out_of_range"
    assert refused(h.node("r", [h.array("x", h.STRING, [h.text("a")], count=2)])) == "tree_truncated"


def test_stored_path():
    both = h.filepath("p", (["C:", "a"], "p1", ".ghz"), (["."], "p1", ".ghz"))
    v = node_json(h.node("r", [both]))["items"][0]
    assert v["type"] == "FilePath" and v["array"] is False
    assert v["value"] == {
        "absolute": {"extension": ".ghz", "file": "p1", "folders": ["C:", "a"]},
        "relative": {"extension": ".ghz", "file": "p1", "folders": ["."]},
    }
    rel = node_json(h.node("r", [h.filepath("p", None, (["."], "p1", ".ghz"))]))["items"][0]["value"]
    assert rel["absolute"] is None and rel["relative"]["file"] == "p1"
    # absolute only and neither are tree-valid forms (they are judged at the object, not here)
    assert node_json(h.node("r", [h.filepath("p", (["C:"], "a", ""), None)]))["items"][0]["value"]["relative"] is None
    assert node_json(h.node("r", [h.filepath("p")]))["items"][0]["value"] == {"absolute": None, "relative": None}
    assert refused(h.node("r", [h.item("p", h.FILEPATH, b"\x02")])) == "tree_malformed"
    assert refused(h.node("r", [h.item("p", h.FILEPATH, b"\x00\x02")])) == "tree_malformed"
    assert refused(h.node("r", [h.item("p", h.FILEPATH, b"\x00")])) == "tree_truncated"
    assert refused(h.node("r", [h.item("p", h.FILEPATH, b"\x01" + h.i32(-1))])) == "tree_malformed"
    assert refused(h.node("r", [h.item("p", h.FILEPATH, b"\x01" + h.i32(3) + h.text("a"))])) == "count_out_of_range"
    assert refused(h.node("r", [h.item("p", h.FILEPATH, b"\x01" + h.i32(2) + h.text("a"))])) == "tree_truncated"
    assert refused(h.node("r", [h.item("p", h.FILEPATH, b"\x01" + h.i32(0) + h.text("a") + b"\x02\xff\xfe" + b"\x00")])) == "string_not_utf8"


def test_folder_count_is_checked_like_an_array_count():
    def path(count, body=b"", absolute=True):
        form = b"\x01" + h.i32(count) + body
        value = form if absolute else b"\x00" + form
        return h.node("r", [h.item("p", h.FILEPATH, value)])
    assert refused(path(-1)) == "tree_malformed"
    assert refused(path(-1), array_elements=0) == "tree_malformed"
    # over the limit and over the bytes that remain: the limit comes first
    with pytest.raises(Refusal) as info:
        parse(path(5), array_elements=4)
    assert (info.value.code, info.value.cause) == ("array_too_long", "an array declares 5 elements; the limit is 4")
    assert refused(path(5)) == "count_out_of_range"
    assert refused(path(5), array_elements=5) == "count_out_of_range"
    # the count is compared with the bytes that remain: 3 fits the 3 bytes left, and then the third folder is missing
    assert refused(path(3, h.text("a") + b"\x00")) == "tree_truncated"
    assert refused(path(4, h.text("a") + b"\x00")) == "count_out_of_range"
    # the same for the relative form
    assert refused(path(5, absolute=False), array_elements=4) == "array_too_long"
    assert refused(path(5, absolute=False)) == "count_out_of_range"
    assert refused(path(-1, absolute=False)) == "tree_malformed"
    # at the limit a path is read; the file name and the extension are not counted against it
    ok = h.node("r", [h.filepath("p", (["a", "b"], "f", ".x"), (["c", "d"], "g", ".y"))])
    assert parse(ok, array_elements=2).count == 1
    assert refused(ok, array_elements=1) == "array_too_long"
    assert parse(h.node("r", [h.filepath("p", ([], "f", ".x"), ([], "g", ""))]), array_elements=0).count == 1


def test_the_folders_of_a_path_are_counted_as_elements():
    totals = _nodes.Totals()
    data = h.node("r", [h.filepath("a", (["C:", "x", "y"], "f", ".ghz"), (["."], "f", ".ghz")),
                        h.array("b", h.INT32, [h.i32(1), h.i32(2)]),
                        h.filepath("c", None, ([], "f", "")),
                        h.filepath("d")],
                  [h.node("k", [h.filepath("p", None, (["..", ".."], "g", ""))])])
    tree = parse(data, totals)
    assert totals.elements == 3 + 1 + 2 + 0 + 0 + 2
    assert tree.subtree_counts(0)[:3] == (2, 5, 8)
    assert tree.subtree_counts(1)[:3] == (1, 1, 2)


def test_trailing_bytes():
    with pytest.raises(Refusal) as info:
        parse(h.node("r") + b"\x00\x00")
    assert info.value.code == "tree_trailing_bytes"
    assert info.value.cause == "2 bytes follow the end of the tree"


def test_deep_nesting_is_not_a_recursion_error():
    data = h.node("x")
    for _ in range(5000):
        data = h.node("x", [], [data])
    tree = parse(data, node_depth=10000)
    assert tree.count == 5001
    text = "".join(_nodes.node_chunks(tree))
    assert text.count('"nodes":[') == 5001
    assert refused(data) == "tree_too_deep"


def test_value_forms():
    def value(code, raw, array=False):
        data = h.node("r", [h.item("x", -code if array else code, raw)])
        return node_json(data)["items"][0]["value"]
    assert value(h.BYTE, b"\xff") == 255
    assert value(h.INT32, b"\xff\xff\xff\xff") == -1
    assert value(h.DATETIME, bytes.fromhex("8096980000000000")) == "10000000"
    assert value(h.DATETIME, b"\xff" * 8) == "-1"
    assert value(h.GUID, bytes.fromhex("000000000c39f54d8778eca7227dc7cb")) == "00000000-390c-4df5-8778-eca7227dc7cb"
    assert value(h.FLOAT32, bytes.fromhex("dddc5c3f")) == "dddc5c3f"
    assert value(h.VERSION, bytes.fromhex("0900000001000000cb660000c9320000")) == "9.1.26315.13001"
    assert value(h.BYTE, h.i32(3) + b"\x01\x02\x03", array=True) == {
        "length": 3, "sha256": hashlib.sha256(b"\x01\x02\x03").hexdigest()}
    assert value(h.GUID, h.i32(0), array=True) == []
    assert value(h.BOOLEAN, h.i32(2) + b"\x01\x00", array=True) == [True, False]
    assert value(h.FLOAT64, h.i32(1) + bytes.fromhex("0000000000000440"), array=True) == ["0000000000000440"]


@pytest.mark.parametrize("code,element,texts", [
    (h.INT32, lambda i: h.i32(i - 30), lambda i: str(i - 30)),
    (h.BOOLEAN, lambda i: bytes([i % 2]), lambda i: "true" if i % 2 else "false"),
    (h.FLOAT32, lambda i: h.i32(i), lambda i: '"%s"' % h.i32(i).hex()),
    (h.FLOAT64, lambda i: h.i32(i) * 2, lambda i: '"%s"' % (h.i32(i) * 2).hex()),
    (h.GUID, lambda i: h.guid(h.instance(i)), lambda i: '"%s"' % h.instance(i)),
    (h.STRING, lambda i: h.text('s"%d' % i), lambda i: '"s\\"%d"' % i),
])
def test_array_digest_starts_at_65(code, element, texts):
    for n in (64, 65, 200):
        data = h.node("r", [h.array("x", code, [element(i) for i in range(n)])])
        v = node_json(data)["items"][0]["value"]
        expected_texts = [texts(i) for i in range(n)]
        if n <= 64:
            assert [_canon.text(e) for e in v] == expected_texts
        else:
            joined = "\n".join(expected_texts).encode("utf-8")
            assert v == {"count": n, "sha256": hashlib.sha256(joined).hexdigest()}


def test_digest_of_texts():
    elements = ["a", 'b"c', "é", "", "e"]
    joined = '"a"\n"b\\"c"\n"é"\n""\n"e"'
    assert _nodes.digest_of_texts(_canon.jstr(e) for e in elements) == hashlib.sha256(joined.encode("utf-8")).hexdigest()


# --- bounded: no escaped text is held (cli.md, "Bounded") ---------------------------

def test_stored_bytes_are_escaped_as_the_text_is():
    """A stored text is escaped as bytes, without decoding it; the result is the text's."""
    import json
    import random
    rng = random.Random(7)
    alphabet = [chr(c) for c in range(0x30)] + ['"', "\\", "/", "é", "€", "\U0001F600", "a", "z", "\x7f", " "]
    for _ in range(400):
        text = "".join(rng.choice(alphabet) for _ in range(rng.randrange(0, 120)))
        raw = text.encode("utf-8")
        assert _canon.jstr(text) == json.dumps(text, ensure_ascii=False)
        for given in (raw, bytearray(raw)):
            assert str(_nodes.escaped_bytes(given), "utf-8") == _canon.escaped(text)
        assert _nodes.stored_text(raw, 0, len(raw)) == _canon.jstr(text)
        assert "".join(_nodes.text_pieces(b"xx" + raw + b"yy", 2, len(raw))) == _canon.jstr(text)
    every = "".join(chr(c) for c in range(0x80))
    assert str(_nodes.escaped_bytes(every.encode("utf-8")), "utf-8") == _canon.escaped(every)
    assert _canon.escaped(every) == json.dumps(every, ensure_ascii=False)[1:-1]
    assert _nodes.escaped_bytes(b"plain") == b"plain"

def _peak_while(fn):
    """The most memory `fn` allocated at one time, in bytes, and what it returned."""
    import gc
    import tracemalloc
    gc.collect()
    tracemalloc.start()
    try:
        before = tracemalloc.get_traced_memory()[0]
        tracemalloc.reset_peak()
        result = fn()
        peak = tracemalloc.get_traced_memory()[1] - before
    finally:
        tracemalloc.stop()
    return peak, result


LONG = 1 << 20                      # stored bytes of one long text; escaped it is six times that
LONG_TEXT = b"\x01" * LONG
LONG_ESCAPED = '"' + "\\u0001" * LONG + '"'
HELD_AT_MOST = LONG // 2            # far below the stored text, let alone the escaped one


def test_a_long_array_of_texts_is_digested_without_holding_them():
    elements = [h.text("")] * 30 + [h.text(LONG_TEXT)] + [h.text("é\U0001F600")] * 34 + [h.text(LONG_TEXT)]
    assert len(elements) == 66
    raw = h.i32(len(elements)) + b"".join(elements)
    texts = ['""'] * 30 + [LONG_ESCAPED] + ['"é\U0001F600"'] * 34 + [LONG_ESCAPED]
    expected = '{"count":66,"sha256":"%s"}' % hashlib.sha256("\n".join(texts).encode("utf-8")).hexdigest()
    del texts
    peak, value = _peak_while(lambda: _nodes.value_text(raw, 0, -h.STRING))
    assert value == expected
    assert peak < HELD_AT_MOST, peak


def test_a_long_text_cut_anywhere_gives_the_same_digest_and_the_same_text():
    # multi-byte characters across every cut: the pieces are whole characters
    text = ("a\x01é€\U0001F600\"\\\n" * 30000)
    stored = h.text(text)
    assert len(stored) > 4 * 65536
    raw = h.i32(65) + stored + h.text("") * 64
    expected = hashlib.sha256((_canon.jstr(text) + '\n""' * 64).encode("utf-8")).hexdigest()
    assert _nodes.value_text(raw, 0, -h.STRING) == '{"count":65,"sha256":"%s"}' % expected
    data = h.node("r", [h.string("s", text), h.array("t", h.STRING, [stored])])
    items = node_json(data)["items"]
    assert items[0]["value"] == text and items[1]["value"] == [text]


def _tree_pieces_of(tree):
    largest = 0
    total = hashlib.sha256()
    for piece in _nodes.node_chunks(tree):
        largest = max(largest, len(piece))
        total.update(piece.encode("utf-8"))
    return largest, total.hexdigest()


@pytest.mark.parametrize("what", ["string", "listed array", "node name", "item name", "folder", "file", "extension"])
def test_the_tree_form_of_a_long_text_comes_in_pieces(what):
    long_text = LONG_TEXT.decode("ascii")
    if what == "string":
        data = h.node("r", [h.string("s", long_text)])
        expected = '{"index":-1,"items":[{"array":false,"index":-1,"name":"s","type":"String","value":%s}],"name":"r","nodes":[]}' % LONG_ESCAPED
    elif what == "listed array":
        data = h.node("r", [h.array("s", h.STRING, [h.text("a"), h.text(LONG_TEXT)])])
        expected = '{"index":-1,"items":[{"array":true,"index":-1,"name":"s","type":"String","value":["a",%s]}],"name":"r","nodes":[]}' % LONG_ESCAPED
    elif what == "node name":
        data = h.node("r", [], [h.node(long_text, index=3)])
        expected = '{"index":-1,"items":[],"name":"r","nodes":[{"index":3,"items":[],"name":%s,"nodes":[]}]}' % LONG_ESCAPED
    elif what == "item name":
        data = h.node("r", [h.int32(long_text, 7)])
        expected = '{"index":-1,"items":[{"array":false,"index":-1,"name":%s,"type":"Integer32","value":7}],"name":"r","nodes":[]}' % LONG_ESCAPED
    else:
        form = {"folder": (["a", long_text], "f", ".x"), "file": (["a"], long_text, ".x"),
                "extension": (["a"], "f", long_text)}[what]
        data = h.node("r", [h.filepath("p", None, form)])
        folders, file, extension = (
            ",".join(LONG_ESCAPED if f is long_text else _canon.jstr(f) for f in form[0]),
            LONG_ESCAPED if form[1] is long_text else _canon.jstr(form[1]),
            LONG_ESCAPED if form[2] is long_text else _canon.jstr(form[2]))
        expected = ('{"index":-1,"items":[{"array":false,"index":-1,"name":"p","type":"FilePath","value":'
                    '{"absolute":null,"relative":{"extension":%s,"file":%s,"folders":[%s]}}}],"name":"r","nodes":[]}'
                    % (extension, file, folders))
    tree = parse(data)
    largest, digest = _tree_pieces_of(tree)
    assert digest == hashlib.sha256(expected.encode("utf-8")).hexdigest()
    assert largest < HELD_AT_MOST, largest
    del expected
    peak, _ = _peak_while(lambda: _tree_pieces_of(tree))
    assert peak < HELD_AT_MOST, peak


# --- the contract's canonical vectors ---------------------------------------------

def _vectors(kind):
    if bundle_root() is None:
        return [pytest.param(None, id="needs-bundle", marks=pytest.mark.skip(reason=SKIP_REASON))]
    return [pytest.param(v, id=v["id"]) for v in load_json("contract", "canonical-vectors.json") if v["kind"] == kind]


CODES = {"Boolean": 1, "Byte": 2, "Integer32": 4, "DateTime64": 64, "Guid128": 128, "Float32": 512,
         "Float64": 1024, "Decimal96": 2048, "Complex128": 4096, "Version": 8192, "String": 16384,
         "FilePath": 65536}


@pytest.mark.parametrize("vector", _vectors("value"))
def test_value_vectors(vector):
    spec = vector["input"]
    stored = bytes.fromhex(spec["stored_hex"])
    code = CODES[spec["type"]]
    if spec["array"]:
        code = -code
        stored = h.i32(spec["count"]) + stored
    # as the stored bytes alone ...
    text = _nodes.value_text(stored, 0, code)
    assert text == vector["canonical_text"]
    assert text.encode("utf-8") == bytes.fromhex(vector["canonical_utf8_hex"])
    # ... and as an item of a node read through the parser
    data = h.node("r", [h.item("x", code, stored)])
    tree = parse(data)
    whole = "".join(_nodes.node_chunks(tree))
    expected_item = '{"array":%s,"index":-1,"name":"x","type":"%s","value":%s}' % (
        "true" if spec["array"] else "false", spec["type"], vector["canonical_text"])
    assert whole == '{"index":-1,"items":[' + expected_item + '],"name":"r","nodes":[]}'


@pytest.mark.parametrize("vector", _vectors("digest"))
def test_digest_vector(vector):
    spec = vector["input"]
    texts = [_canon.jstr(e) for e in spec["elements"]]
    assert "\n".join(texts) == spec["joined_text"]
    digest = _nodes.digest_of_texts(texts)
    assert digest == vector["canonical_text"]
    assert digest.encode("utf-8") == bytes.fromhex(vector["canonical_utf8_hex"])
