"""Objects, clusters, manifests and work (phases 8 to 10), through `inspect`, on archives built here."""

import hashlib
import json

import pytest

import helpers as h
from helpers import Member
import rook_gh2_reader as reader
from rook_gh2_reader import Refusal, _canon

LISTEN = "00000000-0400-48a6-95da-69f309009e06"
SHOUT = "00000000-0f71-4e41-9379-bbc5c94e3bfb"
DTF = "00000000-f321-47fa-97f7-7889aa3f4334"
DFF = "00000000-304f-4153-94ac-221a9195c40e"
IMAGE = "00000000-704a-4f9b-84f7-9fe6e23eb8dc"
CLUSTER = h.CLUSTER
PANEL = h.PANEL
OTHER = "00000000-7c09-46f9-aa88-8c49817f7173"


def _f(path, name, types, presence="optional", indexed=False):
    return {"path": path, "name": name, "indexed": indexed, "channel": "store",
            "value_types": types, "presence": presence}


def _k(name, types, typ, presence="optional"):
    return {"name": name, "indexed": False, "channel": "keyed-bag", "typ": typ,
            "value_types": types, "presence": presence}


def _c(name, types, presence="optional", indexed=False):
    return {"name": name, "indexed": indexed, "channel": "store", "value_types": types, "presence": presence}


COMMON = [
    _f("blob", "kind", ["String"], "always"),
    _f("obj", "__ioid", ["Guid128"], "always"),
    _f("obj", "id", ["Guid128"], "always"),
    _f("obj", "UserName", ["String"]),
]


def _type(type_id, kind, fields=(), bag=(), children=(), traversed=()):
    return {
        "type_id": type_id, "kind": kind, "fields": COMMON + list(fields),
        "children": [{"path": "obj/CustomValues", "multiplicity": "one",
                      "fields": [_k("Attr.Pivot", ["Float32[]"], [102], "always")] + list(bag)}] + list(children),
        "traversed_children": list(traversed),
    }


TABLE = {"revision": "tt", "types": [
    _type(LISTEN, "listen",
          fields=[_f("obj", "DependencyIndex", ["Integer32"], "always"),
                  _f("obj", "Dependency", ["FilePath"], indexed=True)],
          bag=[_k("CreatedBy", ["String"], [10])],
          children=[
              {"path": "obj/Nomen", "multiplicity": "one", "fields": [_c("Name", ["String"], "always")]},
              {"path": "obj/Parameters", "multiplicity": "optional", "fields": []},
              {"path": "obj/Parameters/i[*]", "multiplicity": "indexed",
               "fields": [_c("Access", ["Integer32"], "always"), _c("Channel", ["Float64"], indexed=True)]},
              {"path": "obj/Parameters/i[*]/Nomen", "multiplicity": "one",
               "fields": [_c("Name", ["String"], "always")]},
          ]),
    _type(SHOUT, "shout", bag=[_k("StreamBackup", ["Boolean"], [1]), _k("StreamData", ["Boolean"], [1]),
                               _k("StreamPath", ["String"], [10])]),
    _type(DTF, "data_to_file", bag=[_k("FilePath", ["String"], [10]), _k("Overwrite", ["Boolean"], [1])]),
    _type(DFF, "data_from_file", bag=[_k("ActiveSlot", ["Integer32"], [2]), _k("SlotA", ["String"], [10]),
                                      _k("SlotB", ["String"], [10]), _k("SlotC", ["String"], [10])]),
    _type(IMAGE, "image", bag=[_k("ImageUri", ["String"], [10])]),
    _type(CLUSTER, "cluster", fields=[_f("obj", "InnerDocumentHash", ["Guid128"], "always")],
          traversed=["obj/InnerDocument"]),
]}

PIVOT = ("Attr.Pivot", 102, (-h.FLOAT32, h.i32(2) + bytes(8)))


def bag(entries=(PIVOT,), count=None, name="CustomValues", extra_items=(), extra_children=(), index=-1):
    """A keyed bag. An entry is (key, Typ, (code, raw value)) or (key, Typ, node bytes)."""
    items = [h.int32("Count", len(entries) if count is None else count)]
    items += [h.string("Key", key, index=i) for i, (key, _t, _v) in enumerate(entries)]
    items += [h.int32("Typ", typ, index=i) for i, (_k_, typ, _v) in enumerate(entries)]
    items += [h.item("Val", v[0], v[1], index=i) for i, (_k_, _t, v) in enumerate(entries) if isinstance(v, tuple)]
    children = [h.node("Val", [], [], index=i) for i, (_k_, _t, v) in enumerate(entries) if not isinstance(v, tuple)]
    items = sorted(items + list(extra_items), key=h._item_key)
    return h.node(name, items, sorted(children + list(extra_children), key=h._node_key), index=index)


def sval(text):
    return (h.STRING, h.text(text))


def bval(v):
    return (h.BOOLEAN, b"\x01" if v else b"\x00")


def ival(v):
    return (h.INT32, h.i32(v))


def examined(index, type_id, obj_items=(), obj_children=None, blob_items=None, n=None, entries=(PIVOT,)):
    if obj_children is None:
        obj_children = [bag(entries)]
    if blob_items is None:
        blob_items = [h.string("kind", "k")]
    return h.blob(index, h.obj(type_id, h.instance(index if n is None else n), obj_items, obj_children),
                  blob_items)


REL = (["."], "p1", ".ghz")
ABS = (["C:", "a"], "p1", ".ghz")


def listen(index, items=None, children=None, **kw):
    if items is None:
        items = [h.int32("DependencyIndex", 0)]
    if children is None:
        children = [bag(), h.node("Nomen", [h.string("Name", "L")])]
    return examined(index, LISTEN, items, children, **kw)


def cluster(index, hash_n, inner=None, extra_items=(), type_id=CLUSTER, n=None):
    """A cluster object; `inner` is the list of blobs of the document it carries, or None when bound."""
    items = [h.guid_item("InnerDocumentHash", h.instance(1000 + hash_n))] + list(extra_items)
    children = [bag()]
    if inner is not None:
        children.append(h.document(inner, name="InnerDocument"))
    return examined(index, type_id, items, children, n=n)


def archive(blobs, extra=(), reqs=None, doc=None):
    return h.ghz(h.document(blobs) if doc is None else doc, extra=extra, reqs=reqs)


def inspect(data, table=TABLE, **changes):
    out = reader.inspect(data, table, h.limits(**changes))
    assert out == _canon.dumps(json.loads(out))
    return json.loads(out)


def refused(data, table=TABLE, **changes):
    with pytest.raises(Refusal) as info:
        reader.inspect(data, table, h.limits(**changes))
    return info.value


def code(data, table=TABLE, **changes):
    return refused(data, table, **changes).code


def cause_field(data, **changes):
    r = refused(data, **changes)
    return r.code, r.cause.rsplit(": ", 1)[-1] if ": " in r.cause else r.cause


# --- the result of a small file, in full ---------------------------------------------

def test_result_of_an_empty_document_is_exact():
    doc = h.document([])
    data = h.ghz(doc)
    out = reader.inspect(data, TABLE, h.limits())
    counts = {"bytes": len(doc), "documents": 1, "elements": 0, "items": 1, "nodes": 2, "objects": 0}
    expected = {
        "archive": {
            "entries": [
                {"kind": "other", "name": "version", "sha256": hashlib.sha256(h.VERSION_ENTRY).hexdigest(),
                 "uncompressed": 25},
                {"kind": "node", "name": "Document.root", "sha256": hashlib.sha256(doc).hexdigest(),
                 "uncompressed": len(doc)},
            ],
            "format_version": 2,
            "sha256": hashlib.sha256(data).hexdigest(),
            "size": len(data),
            "version_entry_hex": h.VERSION_ENTRY.hex(),
        },
        "declared": [],
        "documents": [{"doc": "", "objects": 0, "references": 1}],
        "limits_revision": "test",
        "manifests": {"agree": None, "both_present": False, "plugins_txt": None, "requirements": None},
        "objects": [],
        "persistent_data": [],
        "schema": "rook.gh2.inspection/2",
        "table_revision": "tt",
        "unexamined": [],
        "work": {"expanded": counts, "stored": counts},
    }
    assert out == _canon.dumps(expected)


def test_objects_and_unexamined():
    blobs = [h.panel(0), h.blob(1, h.obj(OTHER, h.instance(1))), h.panel(2)]
    r = inspect(archive(blobs))
    assert r["objects"] == [
        {"doc": "", "examined": False, "index": 0, "inner": None, "instance_id": h.instance(0), "type_id": PANEL},
        {"doc": "", "examined": False, "index": 1, "inner": None, "instance_id": h.instance(1), "type_id": OTHER},
        {"doc": "", "examined": False, "index": 2, "inner": None, "instance_id": h.instance(2), "type_id": PANEL},
    ]
    assert r["unexamined"] == [{"count": 2, "type_id": PANEL}, {"count": 1, "type_id": OTHER}]
    assert r["documents"] == [{"doc": "", "objects": 3, "references": 1}]
    assert r["declared"] == []
    assert r["work"]["stored"]["objects"] == 3 and r["work"]["stored"]["nodes"] == 8


def test_the_output_does_not_depend_on_the_source(tmp_path):
    data = archive([h.panel(0), listen(1)])
    p = tmp_path / "x.ghz"
    p.write_bytes(data)
    assert reader.inspect(p, TABLE, h.limits()) == reader.inspect(data, TABLE, h.limits())


# --- D-1 to D-5 ------------------------------------------------------------------------

MALFORMED_ROOT = "object -1 of document  is not laid out as an object"


@pytest.mark.parametrize("doc", [
    h.node("Dokument", [], [h.objects([])]),
    h.node("Document", [], [h.objects([])], index=0),                         # a root with an index
    h.node("Document"),                                                         # no Objects
    h.node("Document", [], [h.node("Objects", [h.int32("No", 0)], index=0)]),   # Objects with an index
    h.node("Document", [], [h.objects([]), h.node("Objects", [h.int32("No", 0)], index=0)]),
    h.node("Document", [], [h.node("Objects")]),                                # no No
    h.node("Document", [], [h.node("Objects", [h.string("No", "0")])]),
    h.node("Document", [], [h.node("Objects", [h.array("No", h.INT32, [h.i32(0)])])]),
    h.node("Document", [], [h.node("Objects", [h.int32("No", 0, index=0)])]),
    h.node("Document", [], [h.node("Objects", [h.int32("No", -1)])]),
    h.node("Document", [], [h.node("Objects", [h.int32("No", 0), h.int32("Zz", 0)])]),
    h.node("Document", [], [h.objects([h.panel(0)], no=2)]),
    h.node("Document", [], [h.objects([h.panel(0)], no=0)]),
    h.node("Document", [], [h.objects([h.panel(0), h.panel(2)])]),             # an index gap
    h.node("Document", [], [h.objects([h.panel(1)])]),                         # starts at 1
    h.node("Document", [], [h.objects([h.blob(-1, h.obj(PANEL, h.instance(0)))])]),
    h.node("Document", [], [h.objects([h.node("blub", [], [h.obj(PANEL, h.instance(0))], index=0)])]),
])
def test_document_rules(doc):
    r = refused(h.ghz(doc))
    assert (r.code, r.cause) == ("object_malformed", MALFORMED_ROOT)


def test_other_content_of_a_document_node_is_not_judged():
    doc = h.document([h.panel(0)], items=[h.boolean("ViewportDragging", False), h.int32("Zz", 1, index=4)],
                     extra_children=[h.node("Backup"), h.node("CustomValues", [h.string("junk", "x")]),
                                     h.node("Whatever", [], [h.node("InnerDocument")])])
    assert inspect(h.ghz(doc))["documents"] == [{"doc": "", "objects": 1, "references": 1}]


@pytest.mark.parametrize("blob", [
    h.node("blob", [], [], index=1),                                             # no obj
    h.node("blob", [], [h.node("obj", [h.guid_item("__ioid", PANEL), h.guid_item("id", h.instance(1))], index=0)], index=1),
    h.node("blob", [], [h.node("extra"), h.obj(PANEL, h.instance(1))], index=1),
    h.node("blob", [], [h.node("object", [h.guid_item("__ioid", PANEL), h.guid_item("id", h.instance(1))])], index=1),
    h.blob(1, h.node("obj", [h.guid_item("id", h.instance(1))])),                # no __ioid
    h.blob(1, h.node("obj", [h.guid_item("__ioid", PANEL)])),                    # no id
    h.blob(1, h.node("obj", [h.string("__ioid", "x"), h.guid_item("id", h.instance(1))])),
    h.blob(1, h.node("obj", [h.guid_item("__ioid", PANEL), h.array("id", h.GUID, [h.guid(h.instance(1))])])),
    h.blob(1, h.node("obj", [h.guid_item("__ioid", PANEL), h.guid_item("id", h.instance(1), index=0)])),
    h.blob(1, h.node("obj", [h.guid_item("__ioid", PANEL), h.guid_item("id", h.instance(1)),
                             h.guid_item("id", h.instance(1), index=0)])),
    h.blob(1, h.node("obj", [h.guid_item("__ioid", PANEL), h.guid_item("__ioid", PANEL, index=3),
                             h.guid_item("id", h.instance(1))])),
])
def test_object_rules(blob):
    r = refused(archive([h.panel(0), blob]))
    assert (r.code, r.cause) == ("object_malformed", "object 1 of document  is not laid out as an object")


def test_objects_are_judged_by_index():
    bad = h.blob(1, h.node("obj", [h.guid_item("id", h.instance(1))]))
    worse = h.blob(2, h.node("obj"))
    assert refused(archive([h.panel(0), bad, worse])).cause.startswith("object 1 of")
    # the whole Objects list (D-3) is judged before any object
    doc = h.node("Document", [], [h.objects([h.blob(0, h.node("obj")), h.panel(2)])])
    assert refused(h.ghz(doc)).cause == MALFORMED_ROOT


# --- an examined object that is read -------------------------------------------------------

def test_listen_is_declared():
    items = [h.int32("DependencyIndex", 3), h.filepath("Dependency", ABS, REL, index=1),
             h.filepath("Dependency", None, REL, index=3), h.string("UserName", "u")]
    children = [bag([PIVOT, ("CreatedBy", 10, sval("me"))]), h.node("Nomen", [h.string("Name", "L")]),
                h.node("Parameters", [], [
                    h.node("i", [h.int32("Access", 1), h.item("Channel", h.FLOAT64, bytes(8), index=0),
                                 h.item("Channel", h.FLOAT64, bytes(8), index=1)],
                           [h.node("Nomen", [h.string("Name", "a")])], index=0),
                    h.node("i", [h.int32("Access", 2)], [h.node("Nomen", [h.string("Name", "b")])], index=1)])]
    r = inspect(archive([h.panel(0), listen(1, items, children)]))
    form_rel = {"extension": ".ghz", "file": "p1", "folders": ["."]}
    form_abs = {"extension": ".ghz", "file": "p1", "folders": ["C:", "a"]}
    assert r["declared"] == [{
        "active_slot": 3, "cluster_boundary": None, "doc": "", "fallback_name": None,
        "index": 1, "kind": "listen", "type_id": LISTEN, "user_name": "u",
        "slots": [{"absolute": form_abs, "relative": form_rel, "slot": 1},
                  {"absolute": None, "relative": form_rel, "slot": 3}],
    }]
    assert r["objects"][1] == {"doc": "", "examined": True, "index": 1, "inner": None,
                               "instance_id": h.instance(1), "type_id": LISTEN}
    assert r["unexamined"] == [{"count": 1, "type_id": PANEL}]


def test_the_other_kinds_are_declared():
    blobs = [
        examined(0, SHOUT),
        examined(1, SHOUT, entries=[PIVOT, ("StreamBackup", 1, bval(True)), ("StreamData", 1, bval(False)),
                                    ("StreamPath", 10, sval("C:\\x/y\\z.gh"))]),
        examined(2, DTF),
        examined(3, DTF, entries=[PIVOT, ("FilePath", 10, sval("")), ("Overwrite", 1, bval(True))]),
        examined(4, DFF),
        examined(5, DFF, entries=[("ActiveSlot", 2, ival(2)), PIVOT, ("SlotA", 10, sval("a")),
                                  ("SlotC", 10, sval("c\u00e9"))]),
        examined(6, IMAGE),
        examined(7, IMAGE, entries=[PIVOT, ("ImageUri", 10, sval("file:///x"))]),
        examined(8, CLUSTER, [h.guid_item("InnerDocumentHash", h.instance(9))],
                 [bag(), h.document([], name="InnerDocument")]),
    ]
    r = inspect(archive(blobs))

    def d(index, kind, type_id, **more):
        return dict({"doc": "", "index": index, "kind": kind, "type_id": type_id}, **more)

    assert r["declared"] == [
        d(0, "shout", SHOUT, cluster_boundary=None, fallback_name=None, stream_backup=None, stream_data=None, stream_path=None, user_name=None),
        d(1, "shout", SHOUT, cluster_boundary=None, fallback_name=None, stream_backup=True, stream_data=False, stream_path="C:\\x/y\\z.gh", user_name=None),
        d(2, "data_to_file", DTF, file_path=None, overwrite=None),
        d(3, "data_to_file", DTF, file_path="", overwrite=True),
        d(4, "data_from_file", DFF, active_slot=None, slots=[]),
        d(5, "data_from_file", DFF, active_slot=2, slots=[{"path": "a", "slot": 0}, {"path": "c\u00e9", "slot": 2}]),
        d(6, "image", IMAGE, image_uri=None),
        d(7, "image", IMAGE, image_uri="file:///x"),
        d(8, "cluster", CLUSTER),
    ]
    assert r["unexamined"] == []


# --- step 1: the keyed bag (K-1 to K-3) ---------------------------------------------------

BAD_BAGS = [
    bag(count=2),                                                    # one more key declared than held
    bag(count=0),
    bag([PIVOT, ("Attr.Pivot", 102, PIVOT[2])]),                     # a key text twice
    bag(extra_items=[h.int32("Zzz", 1)]),                            # an item that is none of the four
    bag(extra_children=[h.node("Other")]),                           # a child not named Val
    bag(extra_children=[h.node("Val", index=0)]),                    # Val[0] as an item and as a node
    bag(extra_items=[h.item("Val", h.INT32, h.i32(1), index=5)]),    # a Val beyond Count
    bag(extra_items=[h.int32("Val", 1)]),                            # a Val with no index
    bag(extra_items=[h.string("Key", "x", index=1)]),                # a Key without Typ and Val
    bag(extra_items=[h.int32("Typ", 1, index=1)]),
    bag(extra_items=[h.int32("Count", 1, index=0)]),                 # a second Count
    h.node("CustomValues"),                                          # no Count
    h.node("CustomValues", [h.string("Count", "1")]),
    h.node("CustomValues", [h.int32("Count", -1)]),
    h.node("CustomValues", [h.int32("Count", 1), h.int32("Key", 5, index=0), h.int32("Typ", 2, index=0),
                            h.int32("Val", 2, index=0)]),            # a Key that is not a String
    h.node("CustomValues", [h.int32("Count", 1), h.string("Key", "k", index=0), h.string("Typ", "2", index=0),
                            h.int32("Val", 2, index=0)]),            # a Typ that is not an Integer32
    h.node("CustomValues", [h.int32("Count", 1), h.string("Key", "k", index=0), h.int32("Typ", 2, index=0)]),
    h.node("CustomValues", [h.int32("Count", 1), h.string("Key", "k", index=1), h.int32("Typ", 2, index=1),
                            h.int32("Val", 2, index=1)]),            # indices that do not start at 0
]


@pytest.mark.parametrize("bad", BAD_BAGS)
def test_keyed_bag_rules(bad):
    data = archive([h.panel(0), listen(1, children=[bad, h.node("Nomen", [h.string("Name", "L")])])])
    r = refused(data)
    assert (r.code, r.cause) == ("object_malformed", "object 1 of document  is not laid out as an object")


def test_a_bag_is_judged_only_inside_an_examined_object():
    for bad in BAD_BAGS[:6]:
        blob = h.blob(0, h.obj(PANEL, h.instance(0), [], [bad]))
        assert inspect(archive([blob]))["objects"][0]["examined"] is False


def test_every_bag_in_an_examined_object_is_judged():
    # a broken bag inside a child the table does not list: step 1 comes before step 4
    children = [bag(), h.node("Nomen", [h.string("Name", "L")]), h.node("Unlisted", [], [BAD_BAGS[0]])]
    assert code(archive([listen(0, children=children)])) == "object_malformed"
    # a broken bag below an indexed child
    params = h.node("Parameters", [], [h.node("i", [h.int32("Access", 1)],
                                              [h.node("CustomValues"), h.node("Nomen", [h.string("Name", "a")])], index=0)])
    children = [bag(), h.node("Nomen", [h.string("Name", "L")]), params]
    assert code(archive([listen(0, children=children)])) == "object_malformed"
    # a whole bag that the table does not list is an unlisted child
    params = h.node("Parameters", [], [h.node("i", [h.int32("Access", 1)],
                                              [bag(), h.node("Nomen", [h.string("Name", "a")])], index=0)])
    children = [bag(), h.node("Nomen", [h.string("Name", "L")]), params]
    assert cause_field(archive([listen(0, children=children)])) == (
        "examined_field_unexpected", "obj/Parameters/i[*]/CustomValues (child)")


# --- step 2: stored paths ---------------------------------------------------------------------

def test_stored_path_forms():
    def with_dep(absolute, relative, type_id=LISTEN):
        items = [h.int32("DependencyIndex", 0), h.filepath("Dependency", absolute, relative, index=0)]
        if type_id == LISTEN:
            return archive([listen(0, items)])
        return archive([h.blob(0, h.obj(type_id, h.instance(0), items))])

    assert inspect(with_dep(ABS, REL))["declared"][0]["slots"][0]["absolute"]["folders"] == ["C:", "a"]
    assert inspect(with_dep(None, REL))["declared"][0]["slots"][0]["absolute"] is None
    for absolute in (ABS, None):
        r = refused(with_dep(absolute, None))
        assert (r.code, r.cause) == ("stored_path_form_unsupported",
                                     "object 0 of document  stores a path in a form no known file shows")
        # in an object of a type the table does not list, the value is carried and not judged
        assert inspect(with_dep(absolute, None, PANEL))["objects"][0]["examined"] is False


def test_paths_are_judged_wherever_they_are_in_an_examined_object():
    bad_path = h.filepath("Where", ABS, None)
    # in an unlisted item, in the blob, in an unlisted child: step 2 comes before steps 3 and 4
    assert code(archive([listen(0, [h.int32("DependencyIndex", 0), bad_path])])) == "stored_path_form_unsupported"
    assert code(archive([listen(0, blob_items=[bad_path, h.string("kind", "k")])])) == "stored_path_form_unsupported"
    children = [bag(), h.node("Nomen", [h.string("Name", "L")]), h.node("Unlisted", [], [h.node("Deep", [bad_path])])]
    assert code(archive([listen(0, children=children)])) == "stored_path_form_unsupported"
    # step 1 comes before step 2
    children = [bag(count=5), h.node("Nomen", [h.string("Name", "L")])]
    assert code(archive([listen(0, [h.int32("DependencyIndex", 0), bad_path], children)])) == "object_malformed"
    # a supported path in an unlisted item is step 4's business
    ok_path = h.filepath("Where", ABS, REL)
    assert cause_field(archive([listen(0, [h.int32("DependencyIndex", 0), ok_path])])) == (
        "examined_field_unexpected", "obj | Where")


# --- step 3: value types ---------------------------------------------------------------------

def test_wrong_types():
    def field(data):
        r = refused(data)
        assert r.code == "examined_field_wrong_type"
        prefix, suffix = "object 0 of document  stores ", " with an unexpected value type"
        assert r.cause.startswith(prefix) and r.cause.endswith(suffix)
        return r.cause[len(prefix):-len(suffix)]

    assert field(archive([listen(0, [h.item("DependencyIndex", h.FLOAT32, bytes(4))])])) == "obj | DependencyIndex"
    assert field(archive([listen(0, [h.array("DependencyIndex", h.INT32, [h.i32(1)])])])) == "obj | DependencyIndex"
    assert field(archive([listen(0, [h.int32("DependencyIndex", 0), h.string("Dependency", "x", index=2)])])) == "obj | Dependency[*]"
    assert field(archive([listen(0, blob_items=[h.int32("kind", 1)])])) == "blob | kind"
    kids = [bag(), h.node("Nomen", [h.int32("Name", 1)])]
    assert field(archive([listen(0, children=kids)])) == "obj/Nomen | Name"
    params = h.node("Parameters", [], [
        h.node("i", [h.int32("Access", 1)], [h.node("Nomen", [h.string("Name", "a")])], index=0),
        h.node("i", [h.string("Access", "1")], [h.node("Nomen", [h.string("Name", "a")])], index=1)])
    kids = [bag(), h.node("Nomen", [h.string("Name", "L")]), params]
    assert field(archive([listen(0, children=kids)])) == "obj/Parameters/i[*] | Access"
    # a key: the value's type, and the Typ
    kids = [bag([("Attr.Pivot", 102, (h.FLOAT32, bytes(4)))]), h.node("Nomen", [h.string("Name", "L")])]
    assert field(archive([listen(0, children=kids)])) == "obj/CustomValues | key:Attr.Pivot"
    kids = [bag([("Attr.Pivot", 104, PIVOT[2])]), h.node("Nomen", [h.string("Name", "L")])]
    assert field(archive([listen(0, children=kids)])) == "obj/CustomValues | key:Attr.Pivot"
    kids = [bag([PIVOT, ("CreatedBy", 10, ival(1))]), h.node("Nomen", [h.string("Name", "L")])]
    assert field(archive([listen(0, children=kids)])) == "obj/CustomValues | key:CreatedBy"


def test_a_wrong_type_comes_before_an_unlisted_field_earlier_in_the_file():
    items = [h.int32("Aaa", 1), h.item("DependencyIndex", h.FLOAT32, bytes(4))]
    assert code(archive([listen(0, items)])) == "examined_field_wrong_type"
    kids = [bag(), h.node("Aaa"), h.node("Nomen", [h.int32("Name", 1)])]
    assert code(archive([listen(0, children=kids)])) == "examined_field_wrong_type"


# --- step 4: unlisted fields -----------------------------------------------------------------

def test_unlisted_fields():
    base_items = [h.int32("DependencyIndex", 0)]
    nomen = h.node("Nomen", [h.string("Name", "L")])

    def field(items=base_items, children=None, **kw):
        r = refused(archive([listen(0, items, children, **kw)]))
        assert r.code == "examined_field_unexpected"
        prefix = "object 0 of document  stores a field its type is not known to store: "
        assert r.cause.startswith(prefix)
        return r.cause[len(prefix):]

    assert field(base_items + [h.int32("Zzz", 1)]) == "obj | Zzz"
    assert field(base_items + [h.int32("Zzz", 1, index=7)]) == "obj | Zzz[*]"
    # listed with an index, stored without one - and the other way round
    assert field(base_items + [h.filepath("Dependency", ABS, REL)]) == "obj | Dependency"
    assert field(base_items + [h.string("UserName", "u", index=0)]) == "obj | UserName[*]"
    assert field(blob_items=[h.string("kind", "k"), h.string("zzz", "k")]) == "blob | zzz"
    assert field(children=[bag([PIVOT, ("Surprise", 10, sval("x"))]), nomen]) == "obj/CustomValues | key:Surprise"
    assert field(children=[bag([PIVOT, ("Surprise", 200, h.node("Val"))]), nomen]) == "obj/CustomValues/Val[*] (child)"
    # a listed key held as a node is an unlisted child too
    assert field(children=[bag([PIVOT, ("CreatedBy", 10, h.node("Val"))]), nomen]) == "obj/CustomValues/Val[*] (child)"
    assert field(children=[bag(), nomen, h.node("PersistentData", [h.int32("x", 1)])]) == "obj/PersistentData (child)"
    assert field(children=[bag(), h.node("Nomen", [h.string("Name", "L")], [h.node("Extras")])]) == "obj/Nomen/Extras (child)"
    assert field(children=[bag(), h.node("Nomen", [h.string("Name", "L"), h.int32("Zzz", 1)])]) == "obj/Nomen | Zzz"
    assert field(children=[bag(), h.node("Nomen", [h.string("Name", "L")], index=2)]) == "obj/Nomen[*] (child)"
    assert field(children=[bag(index=0), nomen]) == "obj/CustomValues[*] (child)"
    params = h.node("Parameters", [], [h.node("i", [h.int32("Access", 1)], [h.node("Nomen", [h.string("Name", "a")])])])
    assert field(children=[bag(), nomen, params]) == "obj/Parameters/i (child)"
    params = h.node("Parameters", [h.int32("n", 1)])
    assert field(children=[bag(), nomen, params]) == "obj/Parameters | n"
    # file order: a node's items, then its children, each child wholly before the next
    assert field(base_items + [h.int32("Zzz", 1)], [bag(), h.node("Aaa"), nomen]) == "obj | Zzz"
    assert field(children=[h.node("Aaa", [h.int32("inside", 1)], [h.node("deeper")]), bag(), h.node("Bbb"), nomen]) == "obj/Aaa (child)"
    assert field(children=[bag([PIVOT, ("Surprise", 10, sval("x"))]), nomen, h.node("Zzz")]) == "obj/CustomValues | key:Surprise"
    assert field(children=[bag(), h.node("Nomen", [h.string("Name", "L"), h.int32("Zzz", 1)]), h.node("Aaa")]) == "obj/Aaa (child)"
    # a name is taken from the file as it is
    assert field(base_items + [h.int32("a/b | c[*]", 1)]) == "obj | a/b | c[*]"
    # a child whose name holds a slash is not the listed path it spells
    assert field(children=[bag(), nomen, h.node("Parameters/i", index=0)]) == "obj/Parameters/i[*] (child)"


def test_step_4_comes_before_step_5():
    assert code(archive([listen(0, [h.int32("Zzz", 1)])])) == "examined_field_unexpected"


# --- step 5: missing fields ------------------------------------------------------------------

def test_missing_fields():
    nomen = h.node("Nomen", [h.string("Name", "L")])

    def field(items=None, children=None, **kw):
        r = refused(archive([listen(0, items, children, **kw)]))
        assert r.code == "examined_field_missing"
        prefix = "object 0 of document  lacks a field its type always stores: "
        assert r.cause.startswith(prefix)
        return r.cause[len(prefix):]

    assert field(items=[]) == "obj | DependencyIndex"
    assert field(blob_items=[]) == "blob | kind"
    assert field(children=[bag()]) == "obj/Nomen (child)"
    assert field(children=[nomen]) == "obj/CustomValues (child)"
    assert field(children=[bag([]), nomen]) == "obj/CustomValues | key:Attr.Pivot"
    assert field(children=[bag(), h.node("Nomen")]) == "obj/Nomen | Name"
    # in each occurrence of its parent
    i0 = h.node("i", [h.int32("Access", 1)], [h.node("Nomen", [h.string("Name", "a")])], index=0)
    assert field(children=[bag(), nomen, h.node("Parameters", [], [i0, h.node("i", [], [h.node("Nomen", [h.string("Name", "a")])], index=1)])]) == "obj/Parameters/i[*] | Access"
    assert field(children=[bag(), nomen, h.node("Parameters", [], [i0, h.node("i", [h.int32("Access", 1)], index=4)])]) == "obj/Parameters/i[*]/Nomen (child)"
    # the table's order: the type's fields (blob, then obj as listed), then its children as listed
    assert field(items=[], children=[bag()]) == "obj | DependencyIndex"
    assert field(items=[], blob_items=[]) == "blob | kind"
    assert field(children=[]) == "obj/CustomValues (child)"
    # an optional child may be absent, an indexed child may occur any number of times
    assert inspect(archive([listen(0, children=[bag(), nomen, h.node("Parameters")])]))["declared"]


# --- step 6: clusters ------------------------------------------------------------------------

def test_a_cluster_carries_a_document():
    inner = [h.panel(0, 50), listen(1, n=51)]
    r = inspect(archive([h.panel(0), cluster(1, 1, inner), h.panel(2)]))
    assert r["documents"] == [{"doc": "", "objects": 3, "references": 1}, {"doc": "/1", "objects": 2, "references": 1}]
    assert [(o["doc"], o["index"]) for o in r["objects"]] == [("", 0), ("", 1), ("", 2), ("/1", 0), ("/1", 1)]
    assert r["objects"][1]["inner"] == {"doc": "/1", "stored": True}
    assert r["objects"][3]["instance_id"] == h.instance(50)
    assert [(d["doc"], d["index"], d["kind"]) for d in r["declared"]] == [("", 1, "cluster"), ("/1", 1, "listen")]
    assert r["unexamined"] == [{"count": 3, "type_id": PANEL}]


def test_nested_and_shared_documents_and_expanded_work():
    innermost = [h.panel(0, 70)]
    middle = [cluster(0, 5, innermost, n=60), h.panel(1, 61)]
    blobs = [cluster(0, 1, middle), cluster(1, 2, [h.panel(0, 80)]), cluster(2, 1), cluster(3, 1), h.panel(4)]
    doc = h.document(blobs)
    reqs = h.requirements()
    r = inspect(h.ghz(doc, reqs=reqs))
    assert r["documents"] == [
        {"doc": "", "objects": 5, "references": 1},
        {"doc": "/0", "objects": 2, "references": 3},
        {"doc": "/0/0", "objects": 1, "references": 1},
        {"doc": "/1", "objects": 1, "references": 1},
    ]
    assert [o["inner"] for o in r["objects"][:5]] == [
        {"doc": "/0", "stored": True}, {"doc": "/1", "stored": True},
        {"doc": "/0", "stored": False}, {"doc": "/0", "stored": False}, None]
    assert [(o["doc"], o["index"]) for o in r["objects"][5:]] == [("/0", 0), ("/0", 1), ("/0/0", 0), ("/1", 0)]
    assert r["objects"][5]["inner"] == {"doc": "/0/0", "stored": True}
    stored, expanded = r["work"]["stored"], r["work"]["expanded"]
    assert stored["documents"] == 4 and stored["objects"] == 9
    assert stored["bytes"] == len(doc) + len(reqs)
    # live(root) = own(root) + 3 live(/0) + live(/1); live(/0) = own(/0) + live(/0/0)
    mid_doc = h.document(middle, name="InnerDocument")
    assert expanded["documents"] == 1 + 3 * 2 + 1
    assert expanded["objects"] == 5 + 3 * (2 + 1) + 1
    assert expanded["bytes"] == stored["bytes"] + 2 * len(mid_doc)
    tree = json.loads(reader.tree(h.ghz(doc, reqs=reqs), h.limits()))

    def count(node):
        n = i = e = 0
        stack = [node]
        while stack:
            x = stack.pop()
            n += 1
            i += len(x["items"])
            for it in x["items"]:
                if it["array"]:
                    e += len(it["value"]) if isinstance(it["value"], list) else it["value"].get("count", it["value"].get("length"))
            stack.extend(x["nodes"])
        return n, i, e

    all_counts = [count(e["node"]) for e in tree["entries"] if e["kind"] == "node"]
    total = tuple(sum(c[k] for c in all_counts) for k in range(3))
    assert (stored["nodes"], stored["items"], stored["elements"]) == total
    doc_node = tree["entries"][1]["node"]
    objects = [n for n in doc_node["nodes"] if n["name"] == "Objects"][0]
    carrier_obj = objects["nodes"][0]["nodes"][0]
    mid = count([n for n in carrier_obj["nodes"] if n["name"] == "InnerDocument"][0])
    assert (expanded["nodes"], expanded["items"], expanded["elements"]) == tuple(total[k] + 2 * mid[k] for k in range(3))


def test_reference_rules():
    def r_of(blobs, **changes):
        r = refused(archive(blobs), **changes)
        return r.code, r.cause

    one = [h.panel(0, 90)]
    # bound to nothing in scope
    assert r_of([cluster(0, 1)]) == ("shared_reference_unresolved", UNRESOLVED % (0, ""))
    # bound to a document carried later in the list
    assert r_of([cluster(0, 1), cluster(1, 1, one)]) == (
        "shared_reference_form_unsupported",
        "object 0 of document  refers to an inner document in an arrangement no known file shows")
    # two carriers under one hash
    assert r_of([cluster(0, 1, one), cluster(1, 1, one)]) == ("shared_reference_ambiguous", AMBIGUOUS % (1, ""))
    assert r_of([cluster(0, 1, one), cluster(1, 1), cluster(2, 1, one)])[0] == "shared_reference_ambiguous"
    # a carrier in a deeper list is not in scope once that list is left
    assert r_of([cluster(0, 2, [cluster(0, 1, [h.panel(0, 92)], n=91)]), cluster(1, 1)]) == (
        "shared_reference_unresolved", UNRESOLVED % (1, ""))


UNRESOLVED = "object %d of document %s refers to an inner document that no carrier in scope stores"
AMBIGUOUS = ("object %d of document %s stores an inner document under a hash that an earlier object of "
             "its list or of an enclosing list already stores one under")


def _documents(blobs, **changes):
    r = inspect(archive(blobs), **changes)
    return [(d["doc"], d["references"]) for d in r["documents"]]


def test_a_bound_object_looks_in_its_own_list_and_in_every_enclosing_list():
    """Description revision 4, section 7: the carriers in scope."""
    one = [h.panel(0, 90)]
    # the enclosing list, before the way down
    blobs = [cluster(0, 1, one), cluster(1, 2, [h.panel(0, 80), cluster(1, 1, n=91)])]
    r = inspect(archive(blobs))
    assert r["documents"] == [{"doc": "", "objects": 2, "references": 1}, {"doc": "/0", "objects": 1, "references": 2},
                              {"doc": "/1", "objects": 2, "references": 1}]
    bound = [o for o in r["objects"] if o["doc"] == "/1" and o["index"] == 1][0]
    assert bound["inner"] == {"doc": "/0", "stored": False}       # shorter than the object's own doc
    # live(root) = own + live(/0) + live(/1), live(/1) = own + live(/0): the document is counted at each use
    assert (r["work"]["expanded"]["documents"], r["work"]["expanded"]["objects"]) == (1 + 1 + (1 + 1), 2 + 1 + (2 + 1))
    assert (r["work"]["stored"]["documents"], r["work"]["stored"]["objects"]) == (3, 5)
    # two lists up, and the nearest list first
    deep = [cluster(0, 1, one), cluster(1, 2, [cluster(0, 3, [cluster(0, 1, n=92)], n=91)])]
    assert _documents(deep) == [("", 1), ("/0", 2), ("/1", 1), ("/1/0", 1)]
    both = [cluster(0, 1, one), cluster(1, 1), cluster(2, 2, [cluster(0, 1, n=91), cluster(1, 1, n=92)])]
    assert _documents(both) == [("", 1), ("/0", 4), ("/2", 1)]
    # an earlier carrier of the list around resolves it also when the own list holds nothing before
    mixed = [cluster(0, 1, one), cluster(1, 2, [cluster(0, 5, one, n=91), cluster(1, 5, n=92), cluster(2, 1, n=93)])]
    assert _documents(mixed) == [("", 1), ("/0", 2), ("/1", 1), ("/1/0", 2)]


def test_what_is_not_in_scope():
    def r_of(blobs, **changes):
        r = refused(archive(blobs), **changes)
        return r.code, r.cause

    one = [h.panel(0, 90)]
    # later in an enclosing list: never looked at, so not "an arrangement no known file shows"
    assert r_of([cluster(0, 2, [cluster(0, 1, n=91)]), cluster(1, 1, one)]) == (
        "shared_reference_unresolved", UNRESOLVED % (0, "/0"))
    # in another cluster's document
    assert r_of([cluster(0, 2, [cluster(0, 1, one, n=91)]), cluster(1, 3, [cluster(0, 1, n=92)])]) == (
        "shared_reference_unresolved", UNRESOLVED % (0, "/1"))
    # in a deeper list
    assert r_of([cluster(0, 2, [cluster(0, 1, one, n=91)]), cluster(1, 1)]) == (
        "shared_reference_unresolved", UNRESOLVED % (1, ""))
    # the object that carries the document the bound object sits in
    assert r_of([cluster(0, 1, [cluster(0, 1, n=91)])]) == ("shared_reference_unresolved", UNRESOLVED % (0, "/0"))
    assert r_of([cluster(0, 7, one), cluster(1, 1, [cluster(0, 2, [cluster(0, 1, n=92)], n=91)])]) == (
        "shared_reference_unresolved", UNRESOLVED % (0, "/1/0"))
    # later in its own list: the one arrangement that is named, wherever the list is
    assert r_of([cluster(0, 2, [cluster(0, 1, n=91), cluster(1, 1, one, n=92)])]) == (
        "shared_reference_form_unsupported",
        "object 0 of document /0 refers to an inner document in an arrangement no known file shows")
    # a later carrier of the own list does not matter when a carrier is in scope: the object is bound,
    # and the later carrier is then the second one under that hash
    assert r_of([cluster(0, 1, one), cluster(1, 2, [cluster(0, 1, n=91), cluster(1, 1, one, n=92)])]) == (
        "shared_reference_ambiguous", AMBIGUOUS % (1, "/1"))


def test_a_hash_is_carried_once_in_scope():
    """C-4 of revision 4: about a carrier in scope, not about one list."""
    one = [h.panel(0, 90)]
    r = refused(archive([cluster(0, 1, one), cluster(1, 2, [cluster(0, 1, [h.panel(0, 93)], n=91)])]))
    assert (r.code, r.cause) == ("shared_reference_ambiguous", AMBIGUOUS % (0, "/1"))
    r = refused(archive([cluster(0, 1, one), cluster(1, 2, [cluster(0, 3, [cluster(0, 1, one, n=92)], n=91)])]))
    assert (r.code, r.cause) == ("shared_reference_ambiguous", AMBIGUOUS % (0, "/1/0"))
    # neither carrier in scope at the other: two stored documents, as GH2 writes them
    siblings = [cluster(0, 2, [cluster(0, 1, one, n=91)]), cluster(1, 3, [cluster(0, 1, one, n=92)])]
    assert _documents(siblings) == [("", 1), ("/0", 1), ("/0/0", 1), ("/1", 1), ("/1/0", 1)]
    deeper_first = [cluster(0, 2, [cluster(0, 1, one, n=91)]), cluster(1, 1, one), cluster(2, 1)]
    assert _documents(deeper_first) == [("", 1), ("/0", 1), ("/0/0", 1), ("/1", 2)]
    # the object that carries the document an object sits in is not in scope at it: the hash may be
    # carried again inside, and what is bound inside is bound to the inner one
    inside = [cluster(0, 1, [cluster(0, 1, one, n=91), cluster(1, 1, n=92)]), cluster(1, 1)]
    assert _documents(inside) == [("", 1), ("/0", 2), ("/0/0", 2)]


def test_a_document_counts_at_the_depth_it_is_used():
    """C-5 of revision 4: at a bound object, the nesting of its list plus the height of the document."""
    one = [h.panel(0, 90)]
    tall = cluster(0, 1, [cluster(0, 5, one, n=91)])                 # /0 has height 2
    used_deeper = [tall, cluster(1, 2, [cluster(0, 1, n=92)])]       # bound in a list at nesting 1: 1 + 2
    assert _documents(used_deeper, cluster_nesting=3) == [("", 1), ("/0", 2), ("/0/0", 1), ("/1", 1)]
    r = refused(archive(used_deeper), cluster_nesting=2)
    assert (r.code, r.cause) == ("cluster_nesting_too_deep", "clusters are nested deeper than 2")
    # a document is as high as what its objects are bound to makes it: /1 has height 3, and is used at nesting 1
    higher = used_deeper + [cluster(2, 3, [cluster(0, 2, n=93)])]
    assert _documents(higher, cluster_nesting=4) == [("", 1), ("/0", 2), ("/0/0", 1), ("/1", 2), ("/2", 1)]
    assert code(archive(higher), cluster_nesting=3) == "cluster_nesting_too_deep"
    # in the carrier's own list the check cannot fail: the carrier passed it
    same_list = [tall, cluster(1, 1)]
    assert _documents(same_list, cluster_nesting=2) == [("", 1), ("/0", 2), ("/0/0", 1)]
    assert code(archive(same_list), cluster_nesting=1) == "cluster_nesting_too_deep"     # at the carrier inside


def test_the_order_at_a_bound_object():
    """C-3, then C-5, then C-6."""
    one = [h.panel(0, 90)]
    tall = cluster(0, 1, [cluster(0, 5, one, n=91)])
    blobs = [tall, cluster(1, 2, [cluster(0, 1, n=92)])]
    assert code(archive(blobs), cluster_nesting=2, shared_references=1) == "cluster_nesting_too_deep"
    assert code(archive(blobs), cluster_nesting=3, shared_references=1) == "too_many_shared_references"
    unresolved = [tall, cluster(1, 2, [cluster(0, 9, n=92)])]
    assert code(archive(unresolved), cluster_nesting=2, shared_references=1) == "shared_reference_unresolved"
    # C-6 counts the objects bound to one document in whatever lists they are
    spread = [cluster(0, 1, one), cluster(1, 2, [cluster(0, 1, n=91)]), cluster(2, 1)]
    assert _documents(spread, shared_references=3) == [("", 1), ("/0", 3), ("/1", 1)]
    r = refused(archive(spread), shared_references=2)
    assert (r.code, r.cause) == ("too_many_shared_references", "an inner document is referred to more than 2 times")


def test_expanded_work_follows_a_binding_into_an_enclosing_list():
    """canonical-form section 4: live(D) = own(D) + the sum of live(I) over every object of D bound to I."""
    leaf = [h.panel(0, 90), h.panel(1, 91)]
    blobs = [cluster(0, 1, [cluster(0, 5, leaf, n=81), cluster(1, 5, n=82)]),         # /0 holds /0/0 twice
             cluster(1, 2, [cluster(0, 1, n=83), cluster(1, 3, [cluster(0, 1, n=84)], n=85)]),
             cluster(2, 1)]
    data = archive(blobs)
    r = inspect(data)
    assert [(d["doc"], d["objects"], d["references"]) for d in r["documents"]] == [
        ("", 3, 1), ("/0", 2, 4), ("/0/0", 2, 2), ("/1", 2, 1), ("/1/1", 1, 1)]
    tree = json.loads(reader.tree(data, h.limits()))["entries"][1]["node"]

    def measure(node, top=True):
        """(nodes, items, elements) of a document node without the InnerDocument nodes below it."""
        if not top and node["name"] == "InnerDocument":
            return [0, 0, 0]
        total = [1, len(node["items"]), 0]
        for item in node["items"]:
            if item["array"]:
                total[2] += len(item["value"]) if isinstance(item["value"], list) else item["value"]["count"]
        for child in node["nodes"]:
            for k, v in enumerate(measure(child, False)):
                total[k] += v
        return total

    def document_node(path):
        node = tree
        for index in path:
            objects = [n for n in node["nodes"] if n["name"] == "Objects"][0]
            obj = objects["nodes"][index]["nodes"][0]
            node = [n for n in obj["nodes"] if n["name"] == "InnerDocument"][0]
        return node

    own = {path: measure(document_node(path)) for path in ((), (0,), (0, 0), (1,), (1, 1))}

    def add(*parts):
        return [sum(p[k] for p in parts) for k in range(3)]

    leaf_live = own[(0, 0)]
    first = add(own[(0,)], leaf_live, leaf_live)
    inner = add(own[(1, 1)], first)
    second = add(own[(1,)], first, inner)
    root = add(own[()], first, second, first)
    e = r["work"]["expanded"]
    assert [e["nodes"], e["items"], e["elements"]] == root
    # documents and objects the same way: /0/0 = (1, 2); /0 = (3, 6); /1/1 = (4, 7); /1 = (8, 15)
    assert (e["documents"], e["objects"]) == (1 + 3 + 8 + 3, 3 + 6 + 15 + 6)
    s = r["work"]["stored"]
    assert (s["documents"], s["objects"]) == (5, 10)
    assert e["bytes"] > s["bytes"]
    # the limits are checked on these counts
    assert code(data, expanded_documents=14) == "work_limit_exceeded"
    assert inspect(data, expanded_documents=15, expanded_objects=30)
    assert code(data, expanded_objects=29) == "work_limit_exceeded"


# --- {field} in a cause: at most 512 bytes of the file's own text (description 5, revision 4) ------

def _mark(whole):
    return "…(%d bytes)" % whole


def test_a_long_field_is_cut_at_512_bytes():
    def field_of(blob):
        r = refused(archive([blob]))
        assert r.code == "examined_field_unexpected"
        head = "object 0 of document  stores a field its type is not known to store: "
        assert r.cause.startswith(head)
        return r.cause[len(head):]

    def with_key(key):
        return examined(0, SHOUT, entries=(PIVOT, (key, 10, sval("v"))))

    lead = "obj/CustomValues | key:"                          # 23 bytes
    # the description's example
    assert field_of(with_key("k" * 600)) == lead + "k" * 489 + _mark(623)
    # exactly 512 bytes is the whole text; one more is cut, and the mark comes on top
    assert field_of(with_key("k" * 489)) == lead + "k" * 489
    assert field_of(with_key("k" * 490)) == lead + "k" * 489 + _mark(513)
    # whole characters only: where byte 512 falls inside one, the run ends before it
    assert field_of(with_key("aa" + "é" * 300)) == lead + "aa" + "é" * 243 + _mark(625)
    assert field_of(with_key("a" + "é" * 300)) == lead + "a" + "é" * 244 + _mark(624)
    assert field_of(with_key("€" * 200)) == lead + "€" * 163 + _mark(623)
    assert field_of(with_key("\U0001F600" * 150)) == lead + "\U0001F600" * 122 + _mark(623)
    # an item's name, with and without an index; a child's name
    name = "z" * 2000
    assert field_of(examined(0, SHOUT, [h.int32(name, 1)])) == "obj | " + "z" * 506 + _mark(2006)
    assert field_of(examined(0, SHOUT, [h.int32(name, 1, index=4)])) == "obj | " + "z" * 506 + _mark(2009)
    assert field_of(examined(0, SHOUT, obj_children=[bag(), h.node(name)])) == "obj/" + "z" * 508 + _mark(2012)
    assert field_of(examined(0, SHOUT, obj_children=[bag(), h.node(name, index=2)])) == "obj/" + "z" * 508 + _mark(2015)
    # the suffix is part of the text that is counted and cut: 506 letters and `[*]` are 515 bytes
    assert field_of(examined(0, SHOUT, [h.int32("z" * 506, 1, index=0)])) == "obj | " + "z" * 506 + _mark(515)
    assert field_of(examined(0, SHOUT, [h.int32("z" * 503, 1, index=0)])) == "obj | " + "z" * 503 + "[*]"
    assert field_of(examined(0, SHOUT, [h.int32("z" * 505, 1, index=0)])) == "obj | " + "z" * 505 + "[" + _mark(514)


def test_a_cause_is_short_however_long_the_name():
    import gc
    import tracemalloc
    size = 1 << 20
    key = "\U0001F600" + "\x01" * (size - 4)
    data = archive([examined(0, SHOUT, entries=(PIVOT, (key, 10, sval("v"))))])
    limits = h.limits()
    gc.collect()
    tracemalloc.start()
    try:
        with pytest.raises(Refusal) as info:
            reader.inspect(data, TABLE, limits)
        peak = tracemalloc.get_traced_memory()[1]
    finally:
        tracemalloc.stop()
    assert info.value.code == "examined_field_unexpected"
    assert info.value.cause.endswith("\x01" + _mark(23 + size))
    assert len(info.value.cause.encode("utf-8")) < 512 + 120
    assert peak < 5 * size, peak                 # the entry and its bag's keys, not the key as text


def test_fields_the_table_names_are_bounded_the_same_way():
    long_name = "N" * 700
    table = {"revision": "x", "types": [_type(SHOUT, "shout", fields=[_f("obj", long_name, ["String"], "always")])]}
    r = refused(archive([examined(0, SHOUT)]), table)
    assert (r.code, r.cause) == (
        "examined_field_missing",
        "object 0 of document  lacks a field its type always stores: obj | " + "N" * 506 + _mark(706))
    r = refused(archive([examined(0, SHOUT, [h.int32(long_name, 1)])]), table)
    assert (r.code, r.cause) == (
        "examined_field_wrong_type",
        "object 0 of document  stores obj | " + "N" * 506 + _mark(706) + " with an unexpected value type")


def test_reference_limits():
    one = [h.panel(0, 90)]
    blobs = [cluster(0, 1, one), cluster(1, 1), cluster(2, 1)]
    assert inspect(archive(blobs), shared_references=3)["documents"][1]["references"] == 3
    r = refused(archive(blobs), shared_references=2)
    assert (r.code, r.cause) == ("too_many_shared_references", "an inner document is referred to more than 2 times")
    assert code(archive([cluster(0, 1, one)]), shared_references=0) == "too_many_shared_references"
    nested = [cluster(0, 1, [cluster(0, 2, [cluster(0, 3, one, n=3)], n=2)])]
    assert [d["doc"] for d in inspect(archive(nested), cluster_nesting=3)["documents"]] == ["", "/0", "/0/0", "/0/0/0"]
    r = refused(archive(nested), cluster_nesting=2)
    assert (r.code, r.cause) == ("cluster_nesting_too_deep", "clusters are nested deeper than 2")
    assert code(archive([cluster(0, 1, one)]), cluster_nesting=0) == "cluster_nesting_too_deep"
    # nesting is judged before the references of the same object
    assert code(archive([cluster(0, 1, one)]), cluster_nesting=0, shared_references=0) == "cluster_nesting_too_deep"


def test_cluster_rules_apply_to_any_object():
    one = [h.panel(0, 90)]
    inner = h.document(one, name="InnerDocument")
    malformed = "object 0 of document  is not laid out as an object"
    # an InnerDocument child without the hash, on a type the table does not list
    r = refused(archive([h.blob(0, h.obj(PANEL, h.instance(0), [], [inner]))]))
    assert (r.code, r.cause) == ("object_malformed", malformed)
    # a hash of another type
    for bad in (h.string("InnerDocumentHash", "x"), h.array("InnerDocumentHash", h.GUID, [h.guid(h.instance(1))]),
                h.guid_item("InnerDocumentHash", h.instance(1), index=0)):
        assert refused(archive([h.blob(0, h.obj(PANEL, h.instance(0), [bad], [inner]))])).cause == malformed
    # an InnerDocument child with an index
    indexed = h.document(one, name="InnerDocument", index=0)
    assert code(archive([h.blob(0, h.obj(PANEL, h.instance(0), [h.guid_item("InnerDocumentHash", h.instance(1))], [indexed]))])) == "object_malformed"
    # an unlisted type that carries and one that is bound are read like a cluster
    hash_item = h.guid_item("InnerDocumentHash", h.instance(1))
    blobs = [h.blob(0, h.obj(PANEL, h.instance(0), [hash_item], [inner])), h.blob(1, h.obj(PANEL, h.instance(1), [hash_item]))]
    r = inspect(archive(blobs))
    assert r["documents"] == [{"doc": "", "objects": 2, "references": 1}, {"doc": "/0", "objects": 1, "references": 2}]
    assert r["objects"][1]["inner"] == {"doc": "/0", "stored": False}
    assert r["declared"] == []
    # an examined type that is not a cluster: the table judges the hash first (step 4)
    assert cause_field(archive([listen(0, [h.int32("DependencyIndex", 0), hash_item])])) == (
        "examined_field_unexpected", "obj | InnerDocumentHash")
    # an examined cluster without its hash: the always-field (step 5) comes before the cluster rules (step 6)
    no_hash = examined(0, CLUSTER, [], [bag(), inner])
    assert cause_field(archive([no_hash])) == ("examined_field_missing", "obj | InnerDocumentHash")


def test_documents_are_walked_depth_first():
    bad_inner_object = [h.blob(0, h.node("obj"))]
    # the inner document of object 0 is judged before object 1
    blobs = [cluster(0, 1, bad_inner_object), h.blob(1, h.node("obj"))]
    r = refused(archive(blobs))
    assert (r.code, r.cause) == ("object_malformed", "object 0 of document /0 is not laid out as an object")
    # but object 0 itself is judged before its inner document
    blobs = [cluster(0, 1, bad_inner_object, extra_items=[h.int32("Zzz", 1)])]
    assert code(archive(blobs)) == "examined_field_unexpected"
    # an inner document node that is not laid out as a document
    broken = h.node("InnerDocument")
    blobs = [h.panel(0), examined(1, CLUSTER, [h.guid_item("InnerDocumentHash", h.instance(9))], [bag(), broken])]
    r = refused(archive(blobs))
    assert (r.code, r.cause) == ("object_malformed", "object -1 of document /1 is not laid out as an object")
    # an unresolved reference in object 1 comes before an unlisted item in object 2
    blobs = [h.panel(0), cluster(1, 1), listen(2, [h.int32("DependencyIndex", 0), h.int32("Zzz", 1)])]
    assert code(archive(blobs)) == "shared_reference_unresolved"


def test_deeply_nested_clusters_do_not_recurse():
    blobs = [h.panel(0, 1)]
    for level in range(300):
        blobs = [cluster(0, level, blobs, n=level + 2)]
    data = archive(blobs)
    r = inspect(data, node_depth=5000, cluster_nesting=300)
    assert len(r["documents"]) == 301
    assert r["documents"][-1]["doc"] == "/0" * 300
    assert code(data, node_depth=5000, cluster_nesting=299) == "cluster_nesting_too_deep"
    assert code(data, node_depth=5000) == "cluster_nesting_too_deep"
    assert code(data) == "tree_too_deep"


# --- phase 9: manifests ------------------------------------------------------------------------

GH = "00000000-390c-4df5-8778-eca7227dc7cb"
MATH = "00000000-745e-4e2f-ac1b-8aa179bb0973"


def test_requirements_are_listed():
    reqs = h.requirements([(GH, "Grasshopper", [PANEL, CLUSTER]), (MATH, "Mathematics", [])])
    r = inspect(archive([h.panel(0)], reqs=reqs))
    assert r["manifests"] == {
        "agree": None, "both_present": False, "plugins_txt": None,
        "requirements": [
            {"core": True, "id": GH, "name": "Grasshopper", "objects": [PANEL, CLUSTER], "version": "9.1.26315.13001"},
            {"core": True, "id": MATH, "name": "Mathematics", "objects": [], "version": "9.1.26315.13001"},
        ],
    }
    many = h.requirements([(GH, "G", [h.instance(i) for i in range(100)])])
    assert inspect(archive([], reqs=many))["manifests"]["requirements"][0]["objects"] == [h.instance(i) for i in range(100)]
    assert inspect(archive([], reqs=h.requirements([])))["manifests"]["requirements"] == []


def _plugin(index=0, drop=None, **replace):
    items = {
        "core": h.boolean("core", True), "id": h.guid_item("id", GH), "name": h.string("name", "G"),
        "objects": h.array("objects", h.GUID, []), "version": h.item("version", h.VERSION, h.i32(1) * 4),
    }
    items.update(replace)
    if drop:
        del items[drop]
    return h.node("plugin", sorted(items.values(), key=h._item_key), index=index)


@pytest.mark.parametrize("reqs", [
    h.node("Requirement", [h.int32("count", 0)]),
    h.node("Requirements", [h.int32("count", 0)], index=0),
    h.node("Requirements"),
    h.node("Requirements", [h.int32("count", 1)]),
    h.node("Requirements", [h.int32("count", 0)], [_plugin()]),
    h.node("Requirements", [h.int32("count", -1)]),
    h.node("Requirements", [h.string("count", "1")], [_plugin()]),
    h.node("Requirements", [h.int32("count", 1, index=0)], [_plugin()]),
    h.node("Requirements", [h.int32("count", 1), h.int32("zzz", 1)], [_plugin()]),
    h.node("Requirements", [h.int32("count", 1)], [_plugin(index=1)]),
    h.node("Requirements", [h.int32("count", 1)], [_plugin(index=-1)]),
    h.node("Requirements", [h.int32("count", 1)], [h.node("plugins", index=0)]),
    h.node("Requirements", [h.int32("count", 2)], [_plugin(0), _plugin(2)]),
    h.node("Requirements", [h.int32("count", 1)], [_plugin(drop="core")]),
    h.node("Requirements", [h.int32("count", 1)], [_plugin(zzz=h.int32("zzz", 1))]),
    h.node("Requirements", [h.int32("count", 1)], [_plugin(core=h.int32("core", 1))]),
    h.node("Requirements", [h.int32("count", 1)], [_plugin(id=h.string("id", GH))]),
    h.node("Requirements", [h.int32("count", 1)], [_plugin(name=h.guid_item("name", GH))]),
    h.node("Requirements", [h.int32("count", 1)], [_plugin(objects=h.guid_item("objects", GH))]),
    h.node("Requirements", [h.int32("count", 1)], [_plugin(objects=h.array("objects", h.STRING, []))]),
    h.node("Requirements", [h.int32("count", 1)], [_plugin(version=h.string("version", "1.2.3.4"))]),
    h.node("Requirements", [h.int32("count", 1)], [_plugin(core=h.boolean("core", True, index=0))]),
    h.node("Requirements", [h.int32("count", 1)],
           [h.node("plugin", sorted([h.boolean("core", True), h.guid_item("id", GH), h.string("name", "G"),
                                     h.array("objects", h.GUID, []), h.item("version", h.VERSION, h.i32(1) * 4)],
                                    key=h._item_key), [h.node("child")], index=0)]),
])
def test_requirements_malformed(reqs):
    r = refused(archive([], reqs=reqs))
    assert (r.code, r.cause) == ("manifest_malformed", "the plug-in manifest Requirements.root is not laid out as a manifest")


STANDARD_LINE = b'STANDARD-390c-4df5-8778-eca7227dc7cb (2.0.0.0)                "Grasshopper"'


def plugins(text):
    return [Member("Plugins.txt", text)]


def test_plugins_txt_is_listed():
    text = (STANDARD_LINE + b"\r\n" + b"\r\n" + b"   \n"
            + b'0000ABCD-745E-4e2f-ac1b-8aa179bb0973 (3) "Oth er (x)"  \n'
            + b'12345678-0000-0000-0000-000000000000  ( 1 )'.replace(b"( 1 )", b"(1.22.333)") + b'   "n\xc3\xa9"')
    r = inspect(archive([], extra=plugins(text)))
    assert r["manifests"] == {
        "agree": None, "both_present": False, "requirements": None,
        "plugins_txt": [
            {"id": GH, "id_text": "STANDARD-390c-4df5-8778-eca7227dc7cb", "name": "Grasshopper", "version": "2.0.0.0"},
            {"id": "0000abcd-745e-4e2f-ac1b-8aa179bb0973", "id_text": "0000ABCD-745E-4e2f-ac1b-8aa179bb0973",
             "name": "Oth er (x)", "version": "3"},
            {"id": "12345678-0000-0000-0000-000000000000", "id_text": "12345678-0000-0000-0000-000000000000",
             "name": "n\u00e9", "version": "1.22.333"},
        ],
    }
    assert r["archive"]["entries"][-1]["kind"] == "text"
    assert inspect(archive([], extra=plugins(b"")))["manifests"]["plugins_txt"] == []
    assert inspect(archive([], extra=plugins(b"\n  \r\n\n")))["manifests"]["plugins_txt"] == []
    # only the entry named exactly Plugins.txt is a manifest
    assert inspect(archive([], extra=[Member("plugins.txt", b"\xff junk")]))["manifests"]["plugins_txt"] is None


@pytest.mark.parametrize("text", [
    b"\xff",
    b"\xef\xbb\xbf" + STANDARD_LINE,                               # a byte-order mark
    b"hello",
    b" " + STANDARD_LINE,                                          # leading space
    STANDARD_LINE + b"\t",
    STANDARD_LINE + b" x",
    STANDARD_LINE + b"\r",                                         # a CR that ends no line
    STANDARD_LINE + b"\r\r\n",
    STANDARD_LINE.replace(b"(2.0.0.0)", b"(2.0.0.0.1)"),           # five numbers
    STANDARD_LINE.replace(b"(2.0.0.0)", b"()"),
    STANDARD_LINE.replace(b"(2.0.0.0)", b"(2.)"),
    STANDARD_LINE.replace(b"(2.0.0.0)", b"(2..0)"),
    STANDARD_LINE.replace(b"(2.0.0.0)", b"(2.a)"),
    STANDARD_LINE.replace(b"(2.0.0.0)", b"( 2.0 )"),
    STANDARD_LINE.replace(b"(2.0.0.0)", b"(\xd9\xa2)"),            # a digit that is not ASCII
    STANDARD_LINE.replace(b"(2.0.0.0)", b"2.0.0.0"),
    STANDARD_LINE.replace(b" (2", b"(2"),                          # no space after the id
    STANDARD_LINE.replace(b') ', b')', 1).replace(b'               "', b'"'),   # no space before the name
    STANDARD_LINE.replace(b"STANDARD", b"standard"),
    STANDARD_LINE.replace(b"STANDARD", b"STANDAR"),
    STANDARD_LINE.replace(b"STANDARD", b"0000000g"),
    STANDARD_LINE.replace(b"STANDARD", b"000000000"),
    STANDARD_LINE.replace(b"-390c-", b"-390-"),
    STANDARD_LINE.replace(b"-390c-", b"_390c-"),
    STANDARD_LINE.replace(b"eca7227dc7cb", b"eca7227dc7c"),
    STANDARD_LINE.replace(b'"Grasshopper"', b'Grasshopper'),
    STANDARD_LINE.replace(b'"Grasshopper"', b'"Grasshopper'),
    STANDARD_LINE.replace(b'"Grasshopper"', b'"Grass"hopper"'),
    STANDARD_LINE.replace(b'"Grasshopper"', b'""'),                # an empty name
    STANDARD_LINE + b"\n" + b"junk\n",
])
def test_plugins_txt_malformed(text):
    r = refused(archive([], extra=plugins(text)))
    assert (r.code, r.cause) == ("manifest_malformed", "the plug-in manifest Plugins.txt is not laid out as a manifest")


def test_both_manifests():
    reqs = h.requirements([(GH, "Grasshopper", []), (MATH, "Mathematics", [])])
    math_line = b'00000000-745E-4E2F-AC1B-8AA179BB0973 (1) "M"'
    r = inspect(archive([], reqs=reqs, extra=plugins(STANDARD_LINE + b"\n" + math_line + b"\n" + STANDARD_LINE)))
    assert r["manifests"]["both_present"] is True and r["manifests"]["agree"] is True
    assert len(r["manifests"]["plugins_txt"]) == 3
    r = inspect(archive([], reqs=reqs, extra=plugins(STANDARD_LINE)))
    assert r["manifests"]["both_present"] is True and r["manifests"]["agree"] is False
    r = inspect(archive([], reqs=h.requirements([]), extra=plugins(b"")))
    assert r["manifests"]["agree"] is True


def test_manifest_order():
    bad_reqs = h.node("Requirement")
    # Requirements.root, then Plugins.txt
    r = refused(archive([], reqs=bad_reqs, extra=plugins(b"junk")))
    assert r.cause == "the plug-in manifest Requirements.root is not laid out as a manifest"
    # objects (phase 8) before manifests (phase 9)
    assert code(archive([h.blob(0, h.node("obj"))], reqs=bad_reqs)) == "object_malformed"
    # node trees (phase 7) before objects, also when the broken tree is the second entry
    data = h.ghz(h.node("NotADocument"), reqs=b"\x02")
    assert code(data) == "tree_truncated"
    # manifests (phase 9) before work (phase 10)
    assert code(archive([], reqs=bad_reqs), total_work=0) == "manifest_malformed"
    assert code(archive([], extra=plugins(b"junk")), expanded_documents=0) == "manifest_malformed"


# --- phase 10: work ------------------------------------------------------------------------------

def test_total_work():
    blobs = [h.blob(0, h.obj(PANEL, h.instance(0), [h.array("a", h.INT32, [h.i32(1), h.i32(2)])]))]
    data = archive(blobs, reqs=h.requirements())
    r = inspect(data)
    s = r["work"]["stored"]
    work = s["nodes"] + s["items"] + s["elements"]
    assert (s["nodes"], s["items"], s["elements"]) == (4 + 2, 4 + 6, 2 + 1)
    assert inspect(data, total_work=work)["work"] == r["work"]
    w = refused(data, total_work=work - 1)
    assert (w.code, w.cause) == ("work_limit_exceeded", "the file exceeds the limit total_work of %d" % (work - 1))


def test_expanded_limits_in_their_order():
    one = [h.panel(0, 90)]
    blobs = [cluster(0, 1, one), cluster(1, 1), h.panel(2)]
    data = archive(blobs)
    e = inspect(data)["work"]["expanded"]
    assert (e["documents"], e["objects"]) == (3, 5)
    assert inspect(data, expanded_documents=3, expanded_objects=5, expanded_bytes=e["bytes"])
    for name, value in (("expanded_documents", 2), ("expanded_objects", 4), ("expanded_bytes", e["bytes"] - 1)):
        r = refused(data, **{name: value})
        assert (r.code, r.cause) == ("work_limit_exceeded", "the file exceeds the limit %s of %d" % (name, value))
    assert refused(data, total_work=0, expanded_documents=0, expanded_objects=0, expanded_bytes=0).cause.startswith(
        "the file exceeds the limit total_work of")
    assert refused(data, expanded_documents=0, expanded_objects=0, expanded_bytes=0).cause.startswith(
        "the file exceeds the limit expanded_documents of")
    assert refused(data, expanded_objects=0, expanded_bytes=0).cause.startswith(
        "the file exceeds the limit expanded_objects of")


def test_expanded_counts_grow_without_anything_being_built():
    # 12 levels, every stored document referred to 8 times: 8**12 documents would be built
    blobs = [h.panel(0, 1)]
    for level in range(12):
        blobs = [cluster(0, 1, blobs, n=10 + level)] + [cluster(i, 1, n=100 + i) for i in range(1, 8)]
    data = archive(blobs)
    largest = 2 ** 53 - 1
    r = inspect(data, expanded_documents=largest, expanded_objects=largest, expanded_bytes=largest)
    assert r["work"]["expanded"]["documents"] == sum(8 ** k for k in range(13))
    assert r["work"]["stored"]["documents"] == 13
    assert code(data) == "work_limit_exceeded"


# --- bundle v2: folders are elements, the output is bounded, stray carriage returns -----------------

def test_the_folders_of_a_path_are_elements_of_the_work():
    deps = [h.int32("DependencyIndex", 0), h.filepath("Dependency", ABS, REL, index=0),
            h.filepath("Dependency", None, REL, index=1)]
    # ABS has 2 folders, REL has 1: 2 + 1 + 1 = 4 folders in the object; the pivot array has 2 elements
    one = listen(0, deps, n=70)
    r = inspect(archive([one]))
    assert r["work"]["stored"]["elements"] == 4 + 2
    assert r["work"]["expanded"]["elements"] == 4 + 2
    # carried once and bound once more: the inner document's folders count again
    blobs = [cluster(0, 1, [one]), cluster(1, 1)]
    r = inspect(archive(blobs))
    stored, expanded = r["work"]["stored"], r["work"]["expanded"]
    assert stored["elements"] == 6 + 2 + 2            # the listen, and the two clusters' pivots
    assert expanded["elements"] == stored["elements"] + 6
    # and they count towards total_work
    work = stored["nodes"] + stored["items"] + stored["elements"]
    assert inspect(archive(blobs), total_work=work)
    assert refused(archive(blobs), total_work=work - 1).cause == "the file exceeds the limit total_work of %d" % (work - 1)
    # in an object of a type the table does not list, too
    plain = h.blob(0, h.obj(PANEL, h.instance(0), [h.filepath("p", ABS, None)]))
    assert inspect(archive([plain]))["work"]["stored"]["elements"] == 2


def test_the_inspection_result_is_bounded_by_result_bytes():
    data = archive([h.panel(0), listen(1), cluster(2, 1, [h.panel(0, 9)])], reqs=h.requirements())
    out = reader.inspect(data, TABLE, h.limits())
    assert reader.inspect(data, TABLE, h.limits(result_bytes=len(out))) == out
    r = refused(data, result_bytes=len(out) - 1)
    assert (r.code, r.cause) == (
        "work_limit_exceeded", "the file exceeds the limit result_bytes of %d" % (len(out) - 1))
    assert code(data, result_bytes=0) == "work_limit_exceeded"
    # the revision of the limits is part of the output, and so of its length
    longer = h.limits(result_bytes=len(out))
    longer["revision"] = "test+1"
    with pytest.raises(Refusal) as info:
        reader.inspect(data, TABLE, longer)
    assert info.value.code == "work_limit_exceeded"
    longer["limits"]["result_bytes"]["value"] = len(out) + 2
    assert len(reader.inspect(data, TABLE, longer)) == len(out) + 2


def test_result_bytes_is_the_last_check_of_all():
    data = archive([cluster(0, 1, [h.panel(0, 9)]), cluster(1, 1)])
    e = inspect(data)["work"]["expanded"]
    for name, value in (("total_work", 0), ("expanded_documents", 2), ("expanded_objects", 2),
                        ("expanded_bytes", e["bytes"] - 1)):
        r = refused(data, result_bytes=0, **{name: value})
        assert r.cause == "the file exceeds the limit %s of %d" % (name, value)
    assert refused(data, result_bytes=0).cause == "the file exceeds the limit result_bytes of 0"
    # objects and manifests come before it as well
    assert code(archive([h.blob(0, h.node("obj"))]), result_bytes=0) == "object_malformed"
    assert code(archive([], extra=plugins(b"junk")), result_bytes=0) == "manifest_malformed"


def test_a_long_result_is_refused_without_being_built():
    blobs = b"".join(h.panel(k) for k in range(120000))
    doc = h.node("Document", [], [h.node("Objects", [h.int32("No", 120000)], [blobs], n_children=120000)])
    data = h.ghz(doc)
    whole = reader.inspect(data, h.EMPTY_TABLE, h.limits(result_bytes=2 ** 53 - 1))
    assert len(whole) > 16777216
    r = refused(data, h.EMPTY_TABLE)
    assert (r.code, r.cause) == ("work_limit_exceeded", "the file exceeds the limit result_bytes of 16777216")
    assert code(data, h.EMPTY_TABLE, result_bytes=len(whole) - 1) == "work_limit_exceeded"
    assert reader.inspect(data, h.EMPTY_TABLE, h.limits(result_bytes=len(whole))) == whole


@pytest.mark.parametrize("text", [
    STANDARD_LINE.replace(b"Grass", b"Gra\rss"),                     # in a name
    STANDARD_LINE.replace(b"Grass", b"Gra\rss") + b"\r\n",
    STANDARD_LINE + b"\r\n" + b" \r \n" + STANDARD_LINE,             # in a line that is otherwise only spaces
    STANDARD_LINE + b"\n\r",                                         # at the very end of the text
    b"\r",
    b"\r\r\n",
    b"\r\n\r",
    STANDARD_LINE.replace(b" (", b"\r("),
])
def test_a_stray_carriage_return_in_plugins_txt_is_refused(text):
    r = refused(archive([], extra=plugins(text)))
    assert (r.code, r.cause) == ("manifest_malformed", "the plug-in manifest Plugins.txt is not laid out as a manifest")


def test_a_carriage_return_directly_before_a_line_feed_is_the_line_end():
    for text in (STANDARD_LINE + b"\r\n", b"\r\n" + STANDARD_LINE + b"\r\n\r\n", b"  \r\n" + STANDARD_LINE + b"   \r\n"):
        assert len(inspect(archive([], extra=plugins(text)))["manifests"]["plugins_txt"]) == 1


def test_what_counts_as_a_later_carrier():
    one = [h.panel(0, 90)]
    inner = h.document(one, name="InnerDocument")
    hash_item = h.guid_item("InnerDocumentHash", h.instance(1001))
    bound = cluster(0, 1)

    def later(obj_node, extra=()):
        return h.node("blob", [h.string("kind", "k")], sorted([obj_node] + list(extra), key=h._node_key), index=1)

    good_obj = h.node("obj", [hash_item], [inner])
    # nothing else about the later object is judged: no __ioid, no id, a second child of the blob
    assert code(archive([bound, later(good_obj)])) == "shared_reference_form_unsupported"
    assert code(archive([bound, later(good_obj, [h.node("zzz")])])) == "shared_reference_form_unsupported"
    # but it must be an `obj` without an index, holding the hash without an index as a Guid128, and an
    # `InnerDocument` without an index
    indexed_obj = h.node("obj", [hash_item], [inner], index=0)
    other_hash = h.node("obj", [h.guid_item("InnerDocumentHash", h.instance(7))], [inner])
    indexed_hash = h.node("obj", [h.guid_item("InnerDocumentHash", h.instance(1001), index=0)], [inner])
    string_hash = h.node("obj", [h.string("InnerDocumentHash", "x")], [inner])
    indexed_inner = h.node("obj", [hash_item], [h.document(one, name="InnerDocument", index=0)])
    no_inner = h.node("obj", [hash_item])
    array_hash = h.node("obj", [h.array("InnerDocumentHash", h.GUID, [h.guid(h.instance(1001))])], [inner])
    for obj_node in (indexed_obj, other_hash, indexed_hash, string_hash, array_hash, indexed_inner, no_inner):
        assert code(archive([bound, later(obj_node)])) == "shared_reference_unresolved"
    # "exactly one" of each of the three: the same name with an index beside the named thing is
    # another node or item and breaks it (description 4 and 7, revision 3), so the blob is no carrier
    indexed_twin = h.node("obj", [hash_item], [inner], index=0)
    hash_twice = h.node("obj", [hash_item, h.guid_item("InnerDocumentHash", h.instance(1001), index=0)], [inner])
    hash_and_other = h.node("obj", [hash_item, h.string("InnerDocumentHash", "x", index=3)], [inner])
    inner_twice = h.node("obj", [hash_item], [inner, h.document(one, name="InnerDocument", index=0)])
    inner_and_leaf = h.node("obj", [hash_item], [inner, h.node("InnerDocument", index=7)])
    assert code(archive([bound, later(good_obj, [indexed_twin])])) == "shared_reference_unresolved"
    assert code(archive([bound, later(good_obj, [h.node("obj", index=5)])])) == "shared_reference_unresolved"
    for obj_node in (hash_twice, hash_and_other, inner_twice, inner_and_leaf):
        assert code(archive([bound, later(obj_node)])) == "shared_reference_unresolved"
    # other children of the blob, of the obj, and other items of the obj do not matter, indexed or not
    busy_obj = h.node("obj", [h.int32("Aaa", 1, index=2), hash_item, h.string("Zzz", "z")],
                      [h.node("Before", index=4), inner, h.node("Other")])
    assert code(archive([bound, later(busy_obj, [h.node("aaa", index=0), h.node("zzz", index=9)])])) == (
        "shared_reference_form_unsupported")
    # a carrier further on is found past a blob that is none
    blobs = [bound, later(hash_twice), h.node("blob", [], [good_obj], index=2)]
    assert code(archive(blobs)) == "shared_reference_form_unsupported"


# --- bounded (cli.md): a long text is written a slice at a time, and must be the same text ------------

LONG = "\x01" * 40000 + "é\U0001F600\"\\\t" + "b" * 40000 + "€"       # longer than two slices


def test_long_texts_in_the_result_are_the_same_texts():
    blobs = [
        examined(0, SHOUT, entries=(PIVOT, ("StreamPath", 10, sval(LONG)))),
        examined(1, DTF, entries=(PIVOT, ("FilePath", 10, sval(LONG)), ("Overwrite", 1, bval(True)))),
        examined(2, DFF, entries=(PIVOT, ("SlotB", 10, sval(LONG)), ("ActiveSlot", 2, ival(1)),
                                  ("SlotC", 10, sval("c")))),
        examined(3, IMAGE, entries=(PIVOT, ("ImageUri", 10, sval(LONG)))),
        listen(4, [h.int32("DependencyIndex", 0),
                   h.filepath("Dependency", ([LONG, "a"], LONG, LONG), (["."], "p", ""), index=0)]),
        cluster(5, 1, [h.panel(0, 90)]),
    ]
    plugin_id = "00000000-390c-4df5-8778-eca7227dc7cb"
    name = LONG.replace('"', "'")                       # a name in Plugins.txt holds no quote
    version = "1" * 40000 + ".2"
    line = ('STANDARD-390c-4df5-8778-eca7227dc7cb (%s) "%s"\n' % (version, name)).encode("utf-8")
    data = archive(blobs, reqs=h.requirements([(plugin_id, LONG, [PANEL])]), extra=plugins(line + line))
    r = inspect(data)
    common = {"doc": ""}
    assert r["declared"] == [
        dict(common, cluster_boundary=None, fallback_name=None, index=0, kind="shout", stream_backup=None, stream_data=None, stream_path=LONG, type_id=SHOUT, user_name=None),
        dict(common, index=1, kind="data_to_file", file_path=LONG, overwrite=True, type_id=DTF),
        dict(common, index=2, kind="data_from_file", active_slot=1, type_id=DFF,
             slots=[{"path": LONG, "slot": 1}, {"path": "c", "slot": 2}]),
        dict(common, index=3, kind="image", image_uri=LONG, type_id=IMAGE),
        dict(common, active_slot=0, cluster_boundary=None, fallback_name=None, index=4, kind="listen", type_id=LISTEN, user_name=None, slots=[{
            "absolute": {"extension": LONG, "file": LONG, "folders": [LONG, "a"]},
            "relative": {"extension": "", "file": "p", "folders": ["."]}, "slot": 0}]),
        dict(common, index=5, kind="cluster", type_id=CLUSTER),
    ]
    m = r["manifests"]
    assert m["requirements"][0]["name"] == LONG
    assert m["plugins_txt"] == [{"id": plugin_id, "id_text": "STANDARD-390c-4df5-8778-eca7227dc7cb",
                                 "name": name, "version": version}] * 2
    assert m["agree"] is True
    # and in the tree form
    out = reader.tree(data, h.limits())
    assert out == _canon.dumps(json.loads(out))
    assert out.count(_canon.jstr(LONG).encode("utf-8")) == 8


def test_a_bag_the_table_does_not_list_declares_nothing():
    """What an object declares is read when the result is written, from the bag that step 1
    judged: the child `obj/CustomValues` the table lists. A bag the table has traversed
    instead was not judged, and declares nothing."""
    walked = {"revision": "x", "types": [{
        "type_id": SHOUT, "kind": "shout", "fields": COMMON, "children": [],
        "traversed_children": ["obj/CustomValues"]}]}
    nothing = [{"cluster_boundary": None, "doc": "", "fallback_name": None, "index": 0, "kind": "shout",
                "stream_backup": None, "stream_data": None, "stream_path": None, "type_id": SHOUT, "user_name": None}]
    good = examined(0, SHOUT, entries=(PIVOT, ("StreamPath", 10, sval("p"))))
    assert inspect(archive([good]), walked)["declared"] == nothing
    broken = examined(0, SHOUT, obj_children=[bag(count=5)])
    assert inspect(archive([broken]), walked)["declared"] == nothing
    assert inspect(archive([good]))["declared"][0]["stream_path"] == "p"


def test_plugin_lines_are_judged_where_they_lie():
    def manifest(text):
        return inspect(archive([], extra=plugins(text)))["manifests"]["plugins_txt"]

    ident = b"STANDARD-390c-4df5-8778-eca7227dc7cb"
    # no plug-in line at all, blank lines of every kind, a last line without its line feed
    assert manifest(b"") == [] and manifest(b"\n \n\r\n   ") == []
    assert [p["name"] for p in manifest(ident + b' (1) "a"\n\n' + ident + b' (2.3) "b c"   ')] == ["a", "b c"]
    assert manifest(ident + b' (1) "a"\r\n')[0] == {
        "id": "00000000-390c-4df5-8778-eca7227dc7cb", "id_text": ident.decode(), "name": "a", "version": "1"}
    # a name of characters of every length, and one that is not UTF-8 in a line that is otherwise one
    assert manifest(ident + ' (1) "é€\U0001F600\x01"\n'.encode("utf-8"))[0]["name"] == "é€\U0001F600\x01"
    for bad in (ident + b' (1) "\xff"\n', b"\xc3\n" + ident + b' (1) "a"\n', ident + b' (1) "a\xe2\x82"',
                ident + b' (1) "a"\n\x80', ident + b' (1) "a"\r', ident + b' (1) "a\rb"\n', b"\r\r\n"):
        assert code(archive([], extra=plugins(bad))) == "manifest_malformed", bad


def test_a_long_plugin_line_is_not_held(tmp_path):
    import gc
    import tracemalloc
    size = 1 << 20
    line = b'STANDARD-390c-4df5-8778-eca7227dc7cb (1.0) "' + b"\x01" * size + b'"\n'
    for text in (line, b'STANDARD-390c-4df5-8778-eca7227dc7cb (' + b"7" * size + b') "n"'):
        data = archive([], extra=plugins(text))
        limits = h.limits(result_bytes=1000)
        gc.collect()
        tracemalloc.start()
        try:
            with pytest.raises(Refusal) as info:
                reader.inspect(data, TABLE, limits)
            peak = tracemalloc.get_traced_memory()[1]
        finally:
            tracemalloc.stop()
        assert info.value.code == "work_limit_exceeded"
        # the entry and the step that expands it: not the line, the name or its escaped text again
        assert peak < 2 * size, peak


def test_what_objects_declare_is_not_held_while_the_file_is_judged():
    import gc
    import tracemalloc
    size = 1 << 20
    text = "\U0001F600" + "\x01" * (size - 4)             # as a str four bytes a character
    blobs = [examined(k, DTF, entries=(PIVOT, ("FilePath", 10, (h.STRING, h.text(text))))) for k in range(6)]
    data = archive(blobs)
    limits = h.limits(result_bytes=1000)
    gc.collect()
    tracemalloc.start()
    try:
        with pytest.raises(Refusal) as info:
            reader.inspect(data, TABLE, limits)
        peak = tracemalloc.get_traced_memory()[1]
    finally:
        tracemalloc.stop()
    assert info.value.code == "work_limit_exceeded"
    # the Document.root entry (six megabytes) and one bag's keys, not six decoded or escaped texts
    assert peak < 8 * size, peak


# --- large results: the output is written in pieces, and must be the same text ---------------------

def test_many_objects_documents_and_references():
    blobs = []
    for i in range(5000):
        if i % 7 == 3:
            blobs.append(cluster(i, i, [h.panel(0, 100000 + i)]))
        elif i % 7 == 5:
            blobs.append(cluster(i, i - 2))                    # bound to the carrier two before it
        else:
            blobs.append(h.panel(i))
    r = inspect(archive(blobs), expanded_documents=10 ** 6)
    carriers = [i for i in range(5000) if i % 7 == 3]
    bound = [i for i in range(5000) if i % 7 == 5]
    assert len(r["objects"]) == 5000 + len(carriers)
    assert [o["index"] for o in r["objects"][:5000]] == list(range(5000))
    assert r["documents"] == [{"doc": "", "objects": 5000, "references": 1}] + [
        {"doc": "/%d" % i, "objects": 1, "references": 2 if i + 2 < 5000 else 1} for i in carriers]
    for i in carriers:
        assert r["objects"][i]["inner"] == {"doc": "/%d" % i, "stored": True}
    for i in bound:
        assert r["objects"][i]["inner"] == {"doc": "/%d" % (i - 2), "stored": False}
    assert [(o["doc"], o["index"], o["instance_id"]) for o in r["objects"][5000:]] == [
        ("/%d" % i, 0, h.instance(100000 + i)) for i in carriers]
    assert [d["index"] for d in r["declared"]] == sorted(carriers + bound)
    assert r["work"]["expanded"]["documents"] == 1 + len(carriers) + len(bound)
    assert r["work"]["expanded"]["objects"] == 5000 + len(carriers) + len(bound)
    assert r["unexamined"] == [{"count": 5000 - len(bound), "type_id": PANEL}]


def test_a_path_with_many_folders():
    folders = ["f%d" % i if i % 3 else "" for i in range(9001)]
    items = [h.int32("DependencyIndex", 0), h.filepath("Dependency", (folders, "a", ".x"), (folders[:5], "b", ""), index=0),
             h.filepath("Dependency", None, ([], "", ""), index=2)]
    data = archive([listen(0, items)])
    r = inspect(data)
    assert r["declared"][0]["slots"] == [
        {"absolute": {"extension": ".x", "file": "a", "folders": folders},
         "relative": {"extension": "", "file": "b", "folders": folders[:5]}, "slot": 0},
        {"absolute": None, "relative": {"extension": "", "file": "", "folders": []}, "slot": 2},
    ]
    tree = reader.tree(data, h.limits())
    assert tree == _canon.dumps(json.loads(tree))
    doc = json.loads(tree)["entries"][1]["node"]
    obj = doc["nodes"][0]["nodes"][0]["nodes"][0]
    dep = [i for i in obj["items"] if i["name"] == "Dependency"]
    assert dep[0]["value"]["absolute"]["folders"] == folders
    assert dep[1]["value"] == {"absolute": None, "relative": {"extension": "", "file": "", "folders": []}}


def test_large_manifests():
    objs = [h.instance(i) for i in range(5000)]
    plugin_ids = ["%08x-0000-4000-8000-%012x" % (i, i) for i in range(4500)]
    reqs = h.requirements([(pid, "p%d" % i, objs if i == 1 else []) for i, pid in enumerate(plugin_ids)])
    lines = b"".join(b'%s (1.%d) "p%d"\n' % (pid.upper().encode(), i, i) for i, pid in enumerate(plugin_ids))
    r = inspect(archive([], reqs=reqs, extra=plugins(lines)))
    m = r["manifests"]
    assert m["agree"] is True and m["both_present"] is True
    assert [p["id"] for p in m["requirements"]] == plugin_ids
    assert m["requirements"][1]["objects"] == objs and m["requirements"][2]["objects"] == []
    assert m["plugins_txt"] == [{"id": pid, "id_text": pid.upper(), "name": "p%d" % i, "version": "1.%d" % i}
                                for i, pid in enumerate(plugin_ids)]
    # one id more on either side, or one id twice on one side only: the sets differ, or do not
    r = inspect(archive([], reqs=reqs, extra=plugins(lines + STANDARD_LINE)))
    assert r["manifests"]["agree"] is False
    r = inspect(archive([], reqs=reqs, extra=plugins(lines.rsplit(b"\n", 2)[0])))
    assert len(r["manifests"]["plugins_txt"]) == 4499
    assert r["manifests"]["agree"] is False
    r = inspect(archive([], reqs=reqs, extra=plugins(lines + lines)))
    assert r["manifests"]["agree"] is True and len(r["manifests"]["plugins_txt"]) == 9000


def test_data_from_file_legacy_source_keys_fallback_and_precedence():
    from pathlib import Path
    shipped_table = json.loads(
        (Path(__file__).resolve().parents[2] / "contracts" / "examined-types-table.json").read_text(encoding="utf-8")
    )
    limits = h.limits()

    # 1) Legacy SourceA/SourceB only, validated directly against the shipped examined-types-table.json.
    legacy_bag = bag(entries=(
        ("ActiveSlot", 2, ival(1)),
        ("Attr.Bounds", 106, (-h.FLOAT32, h.i32(4) + bytes(16))),
        PIVOT,
        ("SourceA", 10, sval(r"C:\legacy\a.ghdata")),
        ("SourceB", 10, sval("relative_b.ghdata")),
    ))
    nomen = h.node("Nomen", sorted([
        h.string("Chapter", "Params"),
        h.string("Info", "Load the contents of a Grasshopper data file."),
        h.string("Name", "Data From File"),
        h.int32("Rank", 0),
        h.string("Section", "Util"),
        h.int32("Slot", 0),
        h.guid_item("__ioid", "00000000-0000-0000-0000-000000000000"),
    ], key=h._item_key), [])
    params = h.node("Parameters", sorted([
        h.int32("MetaMixingBehaviour", 0),
        h.guid_item("__ioid", "00000000-0000-0000-0000-000000000000"),
    ], key=h._item_key), [
        h.node("in", [h.int32("n", 0)], []),
        h.node("out", [h.int32("n", 0)], []),
    ])
    dff_obj = h.obj(DFF, h.instance(7), [h.int32("Threading", 0)], [legacy_bag, nomen, params])
    dff_blob = h.blob(0, dff_obj, [
        h.string("kind", "Grasshopper2.Components.Standard.DataFromFile"),
        h.string("name", "Data From File"),
        h.guid_item("pId", "00000000-390c-4df5-8778-eca7227dc7cb"),
        h.string("pName", "Grasshopper"),
    ])
    res = json.loads(reader.inspect(archive([dff_blob]), shipped_table, limits))
    assert res["declared"] == [{
        "active_slot": 1,
        "doc": "",
        "index": 0,
        "kind": "data_from_file",
        "slots": [
            {"path": r"C:\legacy\a.ghdata", "slot": 0},
            {"path": "relative_b.ghdata", "slot": 1},
        ],
        "type_id": DFF,
    }]

    # 2) Mixed table check: SlotA overrides SourceA when both exist, while SourceB fills slot 1.
    mixed_table = json.loads(json.dumps(shipped_table))
    mixed_bag = bag(entries=(
        ("ActiveSlot", 2, ival(0)),
        ("Attr.Bounds", 106, (-h.FLOAT32, h.i32(4) + bytes(16))),
        PIVOT,
        ("SlotA", 10, sval("primary_a.ghdata")),
        ("SourceA", 10, sval("legacy_a.ghdata")),
        ("SourceB", 10, sval("legacy_b.ghdata")),
    ))
    dff_obj_mixed = h.obj(DFF, h.instance(8), [h.int32("Threading", 0)], [mixed_bag, nomen, params])
    dff_blob_mixed = h.blob(0, dff_obj_mixed, [
        h.string("kind", "Grasshopper2.Components.Standard.DataFromFile"),
        h.string("name", "Data From File"),
        h.guid_item("pId", "00000000-390c-4df5-8778-eca7227dc7cb"),
        h.string("pName", "Grasshopper"),
    ])
    res_mixed = json.loads(reader.inspect(archive([dff_blob_mixed]), mixed_table, limits))
    assert res_mixed["declared"][0]["slots"] == [
        {"path": "primary_a.ghdata", "slot": 0},
        {"path": "legacy_b.ghdata", "slot": 1},
    ]
