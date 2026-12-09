"""Validation of the two contract files a reader is given (cli.md)."""

import copy

import pytest

from conftest import default_limits, needs_bundle, table
from rook_gh2_reader import _limits, _table

NAMES = [
    "archive_bytes", "declared_entries", "actual_entries", "directory_bytes",
    "entry_uncompressed_bytes", "total_uncompressed_bytes", "node_depth", "total_nodes",
    "total_items", "string_bytes", "array_elements", "cluster_nesting", "shared_references",
    "expanded_documents", "expanded_objects", "expanded_bytes", "total_work", "result_bytes",
]

LONE_SURROGATE = chr(0xD800)
LARGEST = 9007199254740991          # 2**53 - 1


def limits_dict(**changes):
    values = {name: {"value": 1000} for name in NAMES}
    for name, value in changes.items():
        values[name] = {"value": value}
    return {"revision": "t", "limits": values}


def test_the_eighteen_names():
    assert list(_limits.NAMES) == NAMES
    assert len(NAMES) == 18


def test_limits_are_read():
    lim = _limits.Limits(limits_dict(node_depth=7, total_work=0, archive_bytes=LARGEST, result_bytes=12))
    assert lim.revision == "t"
    assert lim.node_depth == 7
    assert lim.total_work == 0
    assert lim.archive_bytes == LARGEST
    assert lim.result_bytes == 12
    assert lim.string_bytes == 1000


def test_other_members_are_ignored():
    d = limits_dict()
    d["rule"] = "x"
    d["counting"] = {"anything": 1}
    d["limits"]["node_depth"].update({"corpus_maximum": None, "tight": True, "note": "n", "headroom": -3})
    assert _limits.Limits(d).node_depth == 1000


def test_a_name_that_is_not_one_of_the_eighteen_is_not_valid():
    d = limits_dict()
    d["limits"]["extra_name"] = {"value": 5}
    with pytest.raises(_limits.InvalidLimits):
        _limits.Limits(d)
    d = limits_dict()
    d["limits"]["Node_depth"] = {"value": 5}
    with pytest.raises(_limits.InvalidLimits):
        _limits.Limits(d)


@pytest.mark.parametrize("bad", [-1, 1.0, "5", None, True, False, [1], {"value": 1}, LARGEST + 1, 2 ** 70, -0.0])
def test_a_value_that_is_not_a_non_negative_integer_is_not_valid(bad):
    with pytest.raises(_limits.InvalidLimits):
        _limits.Limits(limits_dict(string_bytes=bad))


@pytest.mark.parametrize("name", NAMES)
def test_a_missing_name_is_not_valid(name):
    d = limits_dict()
    del d["limits"][name]
    with pytest.raises(_limits.InvalidLimits):
        _limits.Limits(d)


def _wrong_shapes():
    good = limits_dict()
    return [
        None, [], "x", {},
        {"limits": good["limits"]},                                  # no revision
        {"revision": 1, "limits": good["limits"]},                   # a revision that is not a string
        {"revision": LONE_SURROGATE, "limits": good["limits"]},      # a revision that is not text
        {"revision": "1"},                                           # no limits
        {"revision": "1", "limits": []},
        {"revision": "1", "limits": {name: 5 for name in NAMES}},    # values that are not objects
    ]


@pytest.mark.parametrize("bad", _wrong_shapes())
def test_a_limits_file_of_the_wrong_shape_is_not_valid(bad):
    with pytest.raises(_limits.InvalidLimits):
        _limits.Limits(bad)


def test_invalid_limits_is_a_value_error():
    assert issubclass(_limits.InvalidLimits, ValueError)
    assert issubclass(_table.InvalidTable, ValueError)


# --- the table -------------------------------------------------------------

TYPE = "00000000-0400-48a6-95da-69f309009e06"


def small_table():
    return {
        "revision": "t1",
        "types": [{
            "type_id": TYPE,
            "kind": "listen",
            "fields": [
                {"path": "blob", "name": "kind", "indexed": False, "channel": "store",
                 "value_types": ["String"], "presence": "always"},
                {"path": "obj", "name": "Dependency", "indexed": True, "channel": "store",
                 "value_types": ["FilePath"], "presence": "optional"},
                {"path": "obj", "name": "DependencyIndex", "indexed": False, "channel": "store",
                 "value_types": ["Integer32"], "presence": "always"},
            ],
            "children": [
                {"path": "obj/CustomValues", "multiplicity": "one", "fields": [
                    {"name": "Attr.Pivot", "indexed": False, "channel": "keyed-bag", "typ": [102],
                     "value_types": ["Float32[]"], "presence": "always"},
                ]},
                {"path": "obj/Parameters/in/i[*]", "multiplicity": "indexed", "fields": []},
            ],
            "traversed_children": ["obj/InnerDocument"],
        }],
    }


def test_table_is_compiled():
    t = _table.Table(small_table())
    assert t.revision == "t1"
    row = t.rows[TYPE]
    assert row.kind == "listen"
    blob = row.nodes[_table.P_BLOB]
    assert blob.store[(b"kind", False)] == frozenset([16384])
    obj = row.nodes[_table.P_OBJ]
    assert obj.store[(b"Dependency", True)] == frozenset([65536])
    bag = row.nodes[_table.P_OBJ + ((b"CustomValues", False),)]
    assert bag.keys[b"Attr.Pivot"] == (frozenset([-512]), frozenset([102]))
    assert _table.P_OBJ + ((b"Parameters", False), (b"in", False), (b"i", True)) in row.nodes
    assert _table.P_OBJ + ((b"InnerDocument", False),) in row.traversed


def test_what_is_always_stored_is_kept_in_the_tables_order():
    row = _table.Table(small_table()).rows[TYPE]
    assert [r[-1] for r in row.required] == [
        "blob | kind", "obj | DependencyIndex", "obj/CustomValues (child)", "obj/CustomValues | key:Attr.Pivot"]


def test_emap_shader_kind_is_valid():
    t = small_table()
    t["types"][0]["kind"] = "emap_shader"
    assert _table.Table(t).rows[TYPE].kind == "emap_shader"


def test_path_text_and_labels():
    path = _table.P_OBJ + ((b"Parameters", False), (b"in", False), (b"i", True))
    assert _table.path_text(path) == "obj/Parameters/in/i[*]"
    assert _table.path_text(_table.P_BLOB) == "blob"
    assert _table.field_label(path, b"Access", False) == "obj/Parameters/in/i[*] | Access"
    assert _table.field_label(_table.P_OBJ, b"Dependency", True) == "obj | Dependency[*]"
    assert _table.field_label(_table.P_OBJ + ((b"CustomValues", False),), b"FilePath", False, key=True) == (
        "obj/CustomValues | key:FilePath")
    assert _table.child_label(_table.P_OBJ + ((b"PersistentData", False),)) == "obj/PersistentData (child)"


def _broken_tables():
    def change(fn):
        t = small_table()
        fn(t)
        return t

    def drop(key):
        return lambda t: t["types"][0].pop(key)

    return [
        None, [], {"revision": "1"}, {"types": []}, {"revision": 1, "types": []},
        {"revision": "1", "types": {}},
        change(drop("type_id")), change(drop("kind")), change(drop("fields")),
        change(drop("children")), change(drop("traversed_children")),
        change(lambda t: t["types"].append(copy.deepcopy(t["types"][0]))),
        change(lambda t: t["types"][0].update(kind="other")),
        change(lambda t: t["types"][0].update(type_id=TYPE.upper())),
        change(lambda t: t["types"][0].update(type_id="not-a-guid")),
        change(lambda t: t["types"][0]["fields"][0].update(value_types=["Text"])),
        change(lambda t: t["types"][0]["fields"][0].update(value_types=[])),
        change(lambda t: t["types"][0]["fields"][0].update(path="elsewhere")),
        change(lambda t: t["types"][0]["fields"][0].update(indexed=1)),
        change(lambda t: t["types"][0]["fields"][0].update(channel="pipe")),
        change(lambda t: t["types"][0]["fields"][0].update(presence="sometimes")),
        change(lambda t: t["types"][0]["fields"][0].pop("name")),
        change(lambda t: t["types"][0]["children"][0].update(multiplicity="many")),
        change(lambda t: t["types"][0]["children"][0].update(path="CustomValues")),
        change(lambda t: t["types"][0]["children"][0]["fields"][0].pop("typ")),
        change(lambda t: t["types"][0]["children"][0]["fields"][0].update(typ=["x"])),
        change(lambda t: t["types"][0]["children"].append(copy.deepcopy(t["types"][0]["children"][0]))),
        change(lambda t: t["types"][0]["fields"].append(copy.deepcopy(t["types"][0]["fields"][0]))),
        change(lambda t: t["types"][0].update(traversed_children=[1])),
        change(lambda t: t.update(revision=LONE_SURROGATE)),
        # a path that ends in [*] is always `indexed`, and only such a path is
        change(lambda t: t["types"][0]["children"][1].update(multiplicity="one")),
        change(lambda t: t["types"][0]["children"][1].update(multiplicity="optional")),
        change(lambda t: t["types"][0]["children"][0].update(multiplicity="indexed")),
        # a keyed-bag field with `indexed` true; an empty `value_types`; an empty `typ` of a keyed-bag field
        change(lambda t: t["types"][0]["children"][0]["fields"][0].update(indexed=True)),
        change(lambda t: t["types"][0]["children"][0]["fields"][0].update(value_types=[])),
        change(lambda t: t["types"][0]["children"][0]["fields"][0].update(typ=[])),
        change(lambda t: t["types"][0]["fields"][0].update(path="obj/Label[*]suffix")),
        change(lambda t: t["types"][0]["children"][0].update(path="obj/Label[*]suffix")),
        change(lambda t: t["types"][0].update(traversed_children=["obj/Label[*]suffix"])),
        change(lambda t: t["types"][0]["children"][1]["fields"].append(
            {"name": "x", "indexed": False, "channel": "store", "value_types": [], "presence": "optional"})),
        change(lambda t: t["types"][0]["fields"].append(
            {"path": "obj", "name": "k", "indexed": False, "channel": "keyed-bag", "typ": [],
             "value_types": ["String"], "presence": "optional"})),
        # cli.md of bundle v4: a value type twice in one `value_types`, a number twice in one `typ`,
        # a path twice in `traversed_children`, a path that is both a child and a traversed child
        change(lambda t: t["types"][0]["fields"][0].update(value_types=["String", "String"])),
        change(lambda t: t["types"][0]["fields"][1].update(value_types=["FilePath", "String", "FilePath"])),
        change(lambda t: t["types"][0]["children"][0]["fields"][0].update(value_types=["Float32[]", "Float32[]"])),
        change(lambda t: t["types"][0]["children"][0]["fields"][0].update(typ=[102, 102])),
        change(lambda t: t["types"][0]["children"][0]["fields"][0].update(typ=[1, 102, 1])),
        change(lambda t: t["types"][0].update(traversed_children=["obj/InnerDocument", "obj/InnerDocument"])),
        change(lambda t: t["types"][0].update(traversed_children=["obj/A", "obj/B[*]", "obj/A"])),
        change(lambda t: t["types"][0].update(traversed_children=["obj/CustomValues"])),
        change(lambda t: t["types"][0].update(traversed_children=["obj/InnerDocument", "obj/Parameters/in/i[*]"])),
        # cli.md of bundle v5: a child path that lies below a traversed child
        change(lambda t: t["types"][0].update(traversed_children=["obj/Parameters"])),
        change(lambda t: t["types"][0].update(traversed_children=["obj/InnerDocument", "obj/Parameters/in"])),
        change(lambda t: t["types"][0]["children"].append(
            {"path": "obj/InnerDocument/Objects", "multiplicity": "one", "fields": []})),
        change(lambda t: (t["types"][0].update(traversed_children=["obj/Things[*]"]),
                          t["types"][0]["children"].append(
                              {"path": "obj/Things[*]/Deep/er", "multiplicity": "optional", "fields": []}))),
        # ... and, where the text is silent, a traversed path below a traversed path (never reached either)
        change(lambda t: t["types"][0].update(traversed_children=["obj/InnerDocument", "obj/InnerDocument/Objects"])),
        change(lambda t: t["types"][0].update(traversed_children=["obj/A/B/C[*]", "obj/A"])),
    ]


def test_a_path_beside_or_above_a_traversed_child_is_valid():
    t = small_table()
    # a name that only begins like the traversed one, the same names with another index mark,
    # a traversed child below a listed child
    t["types"][0]["traversed_children"] = [
        "obj/Param", "obj/Parameters[*]", "obj/Parameters/in/i", "obj/Parameters/i", "obj/CustomValues/Val[*]",
        "obj/InnerDocument"]
    t["types"][0]["children"].append({"path": "obj/InnerDocumentX/Objects", "multiplicity": "optional", "fields": []})
    t["types"][0]["children"].append({"path": "obj/InnerDocumentX", "multiplicity": "optional", "fields": []})
    row = _table.Table(t).rows[TYPE]
    assert len(row.traversed) == 6


def test_what_is_listed_once_is_valid():
    t = small_table()
    # an array and a single value of one type are two value types; so are two numbers
    t["types"][0]["fields"][0]["value_types"] = ["String", "String[]"]
    t["types"][0]["children"][0]["fields"][0].update(typ=[102, 1], value_types=["Float32[]", "Float32"])
    # a path and the same names with an index are two paths
    t["types"][0]["traversed_children"] = ["obj/InnerDocument", "obj/InnerDocument[*]", "obj/CustomValues[*]"]
    row = _table.Table(t).rows[TYPE]
    assert row.nodes[_table.P_BLOB].store[(b"kind", False)] == frozenset([16384, -16384])
    assert row.nodes[_table.P_OBJ + ((b"CustomValues", False),)].keys[b"Attr.Pivot"] == (
        frozenset([-512, 512]), frozenset([102, 1]))
    assert len(row.traversed) == 3


@pytest.mark.parametrize("typ", [[10], [], [5, 5], "x", None, {"a": 1}, 7])
def test_a_typ_member_on_a_store_field_is_ignored(typ):
    t = small_table()
    t["types"][0]["fields"][0]["typ"] = typ
    t["types"][0]["children"][1]["fields"].append(
        {"name": "x", "indexed": False, "channel": "store", "typ": typ, "value_types": ["String"],
         "presence": "optional"})
    row = _table.Table(t).rows[TYPE]
    assert row.nodes[_table.P_BLOB].store[(b"kind", False)] == frozenset([16384])


def test_members_a_reader_does_not_use_are_ignored():
    t = small_table()
    t["rules"] = [{"id": "E-1", "rule": "x"}]
    t["gh2_build"] = 1
    t["types"][0].update(type_name="x", effect_class=2, locations=[], left_out=[{"path": 3}], variation=None)
    t["types"][0]["fields"][0]["witness"] = ["anything"]
    t["types"][0]["children"][0]["witness"] = 5
    assert _table.Table(t).rows[TYPE].kind == "listen"


@pytest.mark.parametrize("bad", _broken_tables())
def test_a_table_of_the_wrong_shape_is_not_valid(bad):
    with pytest.raises(_table.InvalidTable):
        _table.Table(bad)


@needs_bundle
def test_the_contract_files_are_valid():
    lim = _limits.Limits(default_limits())
    assert lim.revision == "2"
    assert lim.archive_bytes == 67108864
    assert lim.node_depth == 64
    assert lim.result_bytes == 16777216
    t = _table.Table(table())
    assert t.revision == "3"
    assert len(t.rows) == 6
    assert {row.kind for row in t.rows.values()} == {
        "listen", "shout", "data_to_file", "data_from_file", "image", "cluster"}
