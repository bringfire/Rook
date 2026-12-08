"""Dedicated Step 3.5 unit tests for R2 (mirrors Step35Tests.cs + UTF-16 boundary checks)."""

import json
import struct

import pytest

import helpers as h
import rook_gh2_reader as reader
from rook_gh2_reader import Refusal, _canon

I32 = struct.Struct("<i").pack

SHOUT_TYPE = "11111111-2222-3333-4444-555555555555"
LISTEN_TYPE = "22222222-2222-3333-4444-555555555555"
EMAP_TYPE = "33333333-2222-3333-4444-555555555555"
CLUSTER_TYPE = h.CLUSTER
PLAIN_TYPE = "00000000-7c09-46f9-aa88-8c49817f7173"
HASH_A = "0a0a0a0a-0b0b-0c0c-0d0d-0e0e0e0e0e0e"


def _f(path, name, types, presence="optional", indexed=False):
    return {
        "path": path, "name": name, "indexed": indexed, "channel": "store",
        "value_types": types, "presence": presence,
    }


def _k(name, types, typ, presence="optional"):
    return {
        "name": name, "indexed": False, "channel": "keyed-bag", "typ": typ,
        "value_types": types, "presence": presence,
    }


def _varint(n):
    out = bytearray()
    while n >= 0x80:
        out.append((n & 0x7F) | 0x80)
        n >>= 7
    out.append(n)
    return bytes(out)


def _utf8_text(s):
    raw = s.encode("utf-8")
    return _varint(len(raw)) + raw


def _path_form(form):
    if form is None:
        return b"\x00"
    folders, file_name, ext = form
    return b"\x01" + I32(len(folders)) + b"".join(_utf8_text(f) for f in folders) + _utf8_text(file_name) + _utf8_text(ext)


def _filepath_bytes(abs_form, rel_form):
    return _path_form(abs_form) + _path_form(rel_form)


def _bag(*entries):
    items = [h.int32("Count", len(entries))]
    for i, (key, typ, code, val) in enumerate(entries):
        items.append(h.string("Key", key, index=i))
        items.append(h.int32("Typ", typ, index=i))
        items.append(h.item("Val", code, val, index=i))
    return h.node("CustomValues", sorted(items, key=h._item_key), [])


EXTENDED_TABLE = {
    "revision": "4",
    "types": [
        {
            "type_id": SHOUT_TYPE,
            "kind": "shout",
            "fields": [
                _f("blob", "kind", ["String"], "always"),
                _f("obj", "Access", ["Integer32"], "always"),
                _f("obj", "ClusterBoundary", ["Integer32"]),
                _f("obj", "FallbackName", ["String"]),
                _f("obj", "UserName", ["String"]),
                _f("obj", "__ioid", ["Guid128"], "always"),
                _f("obj", "id", ["Guid128"], "always"),
            ],
            "children": [{
                "path": "obj/CustomValues", "multiplicity": "one",
                "fields": [
                    _k("StreamPath", ["String"], [10]),
                    _k("StreamData", ["Boolean"], [1]),
                ],
            }],
            "traversed_children": ["obj/PersistentData"],
        },
        {
            "type_id": LISTEN_TYPE,
            "kind": "listen",
            "fields": [
                _f("obj", "ClusterBoundary", ["Integer32"]),
                _f("obj", "Dependency", ["FilePath"], indexed=True),
                _f("obj", "DependencyIndex", ["Integer32"], "always"),
                _f("obj", "FallbackName", ["String"]),
                _f("obj", "UserName", ["String"]),
                _f("obj", "__ioid", ["Guid128"], "always"),
                _f("obj", "id", ["Guid128"], "always"),
            ],
            "children": [],
            "traversed_children": ["obj/PersistentData"],
        },
        {
            "type_id": EMAP_TYPE,
            "kind": "emap_shader",
            "fields": [
                _f("obj", "EnvironmentMap", ["String"]),
                _f("obj", "__ioid", ["Guid128"], "always"),
                _f("obj", "id", ["Guid128"], "always"),
            ],
            "children": [],
            "traversed_children": [],
        },
        {
            "type_id": CLUSTER_TYPE,
            "kind": "cluster",
            "fields": [
                _f("obj", "InnerDocumentHash", ["Guid128"], "always"),
                _f("obj", "__ioid", ["Guid128"], "always"),
                _f("obj", "id", ["Guid128"], "always"),
            ],
            "children": [],
            "traversed_children": ["obj/InnerDocument"],
        },
    ],
}


def test_v5_11_zero_shared_references_refuses_carrier():
    carrier = h.blob(0, h.obj(CLUSTER_TYPE, h.instance(1),
                              [h.guid_item("InnerDocumentHash", HASH_A)],
                              [h.document([h.blob(0, h.obj(PLAIN_TYPE, h.instance(2)))], name="InnerDocument")]))
    data = h.ghz(h.document([carrier]))
    with pytest.raises(Refusal) as exc:
        reader.inspect(data, EXTENDED_TABLE, h.limits(shared_references=0))
    assert exc.value.code == "too_many_shared_references"
    assert exc.value.cause == "an inner document is referred to more than 0 times"


def test_v5_9_long_unlisted_child_name_is_truncated_to_512_utf8_bytes():
    # "obj/" (4 bytes) + 506 ASCII bytes = 510 bytes before "€" (3 bytes, spanning bytes 510..512),
    # forcing backup cleanly to 510 bytes without splitting a UTF-8 codepoint.
    long_name = ("a" * 506) + ("€" * 35)
    total_label_bytes = len(("obj/" + long_name + " (child)").encode("utf-8"))
    assert total_label_bytes == 623
    shout_obj = h.obj(
        SHOUT_TYPE, h.instance(1),
        [h.int32("Access", 0)],
        [_bag(), h.node(long_name, [], [])],
    )
    data = h.ghz(h.document([h.blob(0, shout_obj, [h.string("kind", "shout")])]))
    with pytest.raises(Refusal) as exc:
        reader.inspect(data, EXTENDED_TABLE, h.limits())
    assert exc.value.code == "examined_field_unexpected"
    assert exc.value.cause == (
        "object 0 of document  stores a field its type is not known to store: obj/"
        + ("a" * 506)
        + "…(623 bytes)"
    )


def test_valid_listed_store_field_and_bag_key_longer_than_512_bytes_are_accepted():
    long_store = "s" * 600
    long_bag_key = "k" * 600
    tbl = {
        "revision": "4",
        "types": [{
            "type_id": SHOUT_TYPE,
            "kind": "shout",
            "fields": [
                _f("blob", "kind", ["String"], "always"),
                _f("obj", long_store, ["String"], "always"),
                _f("obj", "__ioid", ["Guid128"], "always"),
                _f("obj", "id", ["Guid128"], "always"),
            ],
            "children": [{
                "path": "obj/CustomValues",
                "multiplicity": "one",
                "fields": [_k(long_bag_key, ["String"], [10], "always")],
            }],
            "traversed_children": [],
        }],
    }
    shout_obj = h.obj(
        SHOUT_TYPE, h.instance(1),
        [h.string(long_store, "ok")],
        [_bag((long_bag_key, 10, h.STRING, h.text("ok")))],
    )
    data = h.ghz(h.document([h.blob(0, shout_obj, [h.string("kind", "shout")])]))
    parsed = json.loads(reader.inspect(data, tbl, h.limits()))
    assert parsed["schema"] == "rook.gh2.inspection/2"


def test_persistent_data_exceeding_result_bytes_refuses_piecewise():
    big_tau = "T" * 40000
    unexamined_obj = h.obj(
        PLAIN_TYPE, h.instance(5), [],
        [h.node("PersistentData", [h.string("τ", big_tau)], [])],
    )
    data = h.ghz(h.document([h.blob(0, unexamined_obj)]))
    with pytest.raises(Refusal) as exc:
        reader.inspect(data, EXTENDED_TABLE, h.limits(result_bytes=20000))
    assert exc.value.code == "work_limit_exceeded"


def test_listen_shout_and_emap_shader_declared_fields_and_persistent_data_schema_v2():
    listen_obj = h.obj(
        LISTEN_TYPE, h.instance(2),
        [
            h.int32("ClusterBoundary", 1),
            h.item("Dependency", h.FILEPATH, _filepath_bytes((["C:", "proj"], "p", ".ghz"), (["."], "p", ".ghz")), index=0),
            h.int32("DependencyIndex", 0),
            h.string("FallbackName", "fb"),
            h.string("UserName", "GridSpacing"),
        ],
        [
            h.node(
                "PersistentData",
                [h.string("τ", "System.Double")],
                [h.node("Branch", [h.string("τ", "System.Int32")], [], index=0)],
            )
        ],
    )
    shout_obj = h.obj(
        SHOUT_TYPE, h.instance(3),
        [
            h.int32("Access", 0),
            h.int32("ClusterBoundary", 2),
            h.string("UserName", "GridSpacing"),
        ],
        [_bag(("StreamData", 1, h.BOOLEAN, b"\x00"))],
    )
    emap_obj = h.obj(
        EMAP_TYPE, h.instance(4),
        [h.string("EnvironmentMap", "C:\\maps\\env.png")],
        [],
    )
    # Include both BMP (U+E000) and non-BMP (U+10000) to assert UTF-16 code-unit sort order:
    # In UTF-16: "\U00010000" -> D800 DC00 (0xD800 < 0xE000), whereas in UTF-8/codepoints U+E000 < U+10000.
    unexamined_obj = h.obj(
        PLAIN_TYPE, h.instance(5),
        [],
        [
            h.node("Parameters", [], [
                h.node("in", [], [
                    h.node("i", [], [
                        h.node(
                            "PersistentData",
                            [h.string("τ", "Z.Last"), h.string("τ", "\uE000.Tree", index=0), h.string("τ", "\U00010000.Tree", index=1)],
                            [
                                h.node("b", [h.string("τ", "\uE000.Twig")], [], index=0),
                                h.node("b", [h.string("τ", "\U00010000.Twig")], [], index=1),
                            ],
                        )
                    ], index=1)
                ])
            ])
        ],
    )
    data = h.ghz(h.document([
        h.blob(0, listen_obj),
        h.blob(1, shout_obj, [h.string("kind", "shout")]),
        h.blob(2, emap_obj),
        h.blob(3, unexamined_obj),
    ]))

    out = reader.inspect(data, EXTENDED_TABLE, h.limits())
    assert out == _canon.dumps(json.loads(out))
    parsed = json.loads(out)
    assert parsed["schema"] == "rook.gh2.inspection/2"

    declared = parsed["declared"]
    assert len(declared) == 3
    assert declared[0]["kind"] == "listen"
    assert declared[0]["cluster_boundary"] == 1
    assert declared[0]["fallback_name"] == "fb"
    assert declared[0]["user_name"] == "GridSpacing"
    assert len(declared[0]["slots"]) == 1

    assert declared[1]["kind"] == "shout"
    assert declared[1]["cluster_boundary"] == 2
    assert declared[1]["fallback_name"] is None
    assert declared[1]["user_name"] == "GridSpacing"

    assert declared[2]["kind"] == "emap_shader"
    assert declared[2]["environment_map"] == "C:\\maps\\env.png"

    pd = parsed["persistent_data"]
    assert len(pd) == 2
    assert pd[0] == {
        "doc": "",
        "index": 0,
        "path": "obj/PersistentData",
        "tree_types": ["System.Double"],
        "twig_types": ["System.Int32"],
    }
    assert pd[1] == {
        "doc": "",
        "index": 3,
        "path": "obj/Parameters/in/i[1]/PersistentData",
        "tree_types": ["Z.Last", "\U00010000.Tree", "\uE000.Tree"],
        "twig_types": ["\U00010000.Twig", "\uE000.Twig"],
    }
