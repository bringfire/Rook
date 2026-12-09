"""The frozen bundle: development fixtures, negatives, boundary cases, and no input that raises.

Every test here needs ROOK_GH2_FIXTURES (the bundle's folder) and is skipped without it.
"""

import json
import re

import pytest

from conftest import (bundle_index, bundle_path, bundle_root, cases, default_limits, limits_named, load_json,
                      needs_bundle, read_bytes, table)
import rook_gh2_reader as reader
from rook_gh2_reader import Refusal, _canon

NUMERIC = {"limit", "size", "count", "index", "first", "second", "version", "expected", "type", "offset"}


def outcome(fn, *args):
    """What the command line would print: the result's bytes, or the refusal's."""
    try:
        return fn(*args)
    except Refusal as r:
        return _canon.dumps({"refused": {"cause": r.cause, "code": r.code}})


_CONTRACT = {}


def contract_codes():
    if not _CONTRACT:
        for c in load_json("contract", "refusal-codes.json")["codes"]:
            pattern = re.escape(c["cause_template"])
            for p in c["parameters"]:
                group = r"-?[0-9]+" if p in NUMERIC else r".*"
                pattern = pattern.replace(re.escape("{" + p + "}"), "(?:" + group + ")")
            _CONTRACT[c["code"]] = (c["phase"], re.compile(pattern, re.S))
    return _CONTRACT


def limits_of(made_or_case):
    name = made_or_case["expected"]["limits"]
    return limits_named("contract/limits.json" if name == "limits.json" else "limits/" + name)


# --- 1. development fixtures ------------------------------------------------------------

@pytest.mark.parametrize("case", cases("fixtures"))
def test_development_fixture(case):
    data = read_bytes(*case["file"].split("/"))
    expected = read_bytes(*case["expected"].split("/"))
    assert case["limits"] == "contract/limits.json"
    out = outcome(reader.inspect, data, table(), default_limits())
    assert out == expected
    parsed = json.loads(out)
    if case["disposition"] == "read":
        assert "refused" not in parsed
    else:
        assert parsed["refused"]["code"] == case["code"]


@needs_bundle
def test_the_index_lists_every_file_of_the_bundle():
    import os
    index = bundle_index()
    listed = {os.path.basename(c["file"]) for c in index["fixtures"]}
    on_disk = {n for n in os.listdir(os.path.join(bundle_root(), "fixtures", "dev")) if n.endswith(".ghz")}
    assert listed == on_disk
    assert {c["id"] for c in index["negatives"]} == set(os.listdir(os.path.join(bundle_root(), "negatives")))
    assert {c["id"] for c in index["boundary"]} == set(os.listdir(os.path.join(bundle_root(), "boundary")))


@needs_bundle
def test_tree_of_every_development_fixture_agrees_with_its_facts_and_its_inspection():
    """`tree` has no expected files in the bundle. What can be checked: it is canonical, its
    entries are the facts' zip members in order, and the nodes, items and array elements it
    lists are the ones `inspect` counts as stored."""
    for case in bundle_index()["fixtures"]:
        data = read_bytes(*case["file"].split("/"))
        facts = load_json(*(case["file"][:-len(".ghz")] + ".facts.json").split("/"))
        out = reader.tree(data, default_limits())
        tree = json.loads(out)
        assert out == _canon.dumps(tree)
        assert list(tree) == ["entries"]
        assert [e["name"] for e in tree["entries"]] == [m["name"] for m in facts["zip_members"]]
        nodes = items = elements = 0
        for entry, member in zip(tree["entries"], facts["zip_members"]):
            if entry["kind"] == "node":
                assert sorted(entry) == ["kind", "name", "node"]
                stack = [entry["node"]]
                while stack:
                    node = stack.pop()
                    assert sorted(node) == ["index", "items", "name", "nodes"]
                    nodes += 1
                    items += len(node["items"])
                    for item in node["items"]:
                        assert sorted(item) == ["array", "index", "name", "type", "value"]
                        if item["array"]:
                            value = item["value"]
                            if isinstance(value, list):
                                elements += len(value)
                            else:
                                elements += value["length"] if item["type"] == "Byte" else value["count"]
                        elif item["type"] == "FilePath":
                            for form in (item["value"]["absolute"], item["value"]["relative"]):
                                if form is not None:
                                    elements += len(form["folders"])     # v2: folders are elements
                    stack.extend(node["nodes"])
            else:
                assert entry == {"kind": entry["kind"], "name": member["name"],
                                 "length": member["uncompressed"], "sha256": member["sha256"]}
        expected = json.loads(read_bytes(*case["expected"].split("/")))
        if "refused" not in expected:
            stored = expected["work"]["stored"]
            assert (nodes, items, elements) == (stored["nodes"], stored["items"], stored["elements"])


# --- 2. negatives -----------------------------------------------------------------------

@pytest.mark.parametrize("case", cases("negatives"))
def test_negative(case):
    made = load_json("negatives", case["id"], "made.json")
    data = read_bytes("negatives", case["id"], "file.ghz")
    limits = limits_of(made)
    code = made["expected"]["code"]
    assert made["expected"]["disposition"] == "refuse" and code == case["code"]
    with pytest.raises(Refusal) as info:
        reader.inspect(data, table(), limits)
    assert info.value.code == code
    phase, pattern = contract_codes()[code]
    assert pattern.fullmatch(info.value.cause), info.value.cause
    assert phase == made["phase"]
    if case["id"].startswith("limit-") and code == "work_limit_exceeded":
        name = case["id"][len("limit-"):-len("-over")]
        value = limits["limits"][name]["value"]
        assert info.value.cause == "the file exceeds the limit %s of %d" % (name, value)
    # `tree` applies phases 1 to 7, then result_bytes
    if phase <= 7:
        with pytest.raises(Refusal) as tree_info:
            reader.tree(data, limits)
        assert tree_info.value.code == code
    elif case["id"] == "limit-result_bytes-over":
        with pytest.raises(Refusal) as tree_info:
            reader.tree(data, limits)
        assert (tree_info.value.code, tree_info.value.cause) == (
            "work_limit_exceeded",
            "the file exceeds the limit result_bytes of %d" % limits["limits"]["result_bytes"]["value"])
    else:
        assert json.loads(reader.tree(data, limits))["entries"]


# --- 3. boundary cases ------------------------------------------------------------------

@pytest.mark.parametrize("case", cases("boundary"))
def test_boundary(case):
    made = load_json("boundary", case["id"], "made.json")
    data = read_bytes("boundary", case["id"], "file.ghz")
    expected = read_bytes("boundary", case["id"], "expected.json")
    assert made["expected"]["disposition"] == "read"
    limits = limits_of(made)
    out = reader.inspect(data, table(), limits)
    assert out == expected
    assert len(out) <= limits["limits"]["result_bytes"]["value"]
    tree_code = made["expected"].get("tree_code")
    assert case.get("tree_code") == tree_code
    if tree_code is None:
        tree = reader.tree(data, limits)
        assert tree.startswith(b'{"entries":[') and len(tree) <= limits["limits"]["result_bytes"]["value"]
    else:
        with pytest.raises(Refusal) as info:
            reader.tree(data, limits)
        assert info.value.code == tree_code


@needs_bundle
def test_result_bytes_cases_sit_exactly_at_the_limit():
    data = read_bytes("boundary", "limit-result_bytes-at", "file.ghz")
    tree = reader.tree(data, limits_named("limits/result_bytes=96760.json"))
    assert len(tree) == 96760
    assert reader.tree(data, limits_named("limits/result_bytes=96761.json")) == tree
    result = reader.inspect(data, table(), limits_named("limits/result_bytes=6788.json"))
    assert len(result) == 6788
    for fn, args in ((reader.inspect, (data, table(), limits_named("limits/result_bytes=6787.json"))),
                     (reader.tree, (data, limits_named("limits/result_bytes=6788.json")))):
        with pytest.raises(Refusal) as info:
            fn(*args)
        assert info.value.code == "work_limit_exceeded" and "result_bytes" in info.value.cause


# --- 5. no input makes inspect or tree raise anything but Refusal -----------------------

@pytest.mark.parametrize("case", cases("negatives"))
def test_negative_raises_nothing_but_refusal(case):
    data = read_bytes("negatives", case["id"], "file.ghz")
    for step in (97, 13):
        for cut in range(0, len(data), step):
            piece = data[:cut]
            assert isinstance(outcome(reader.inspect, piece, table(), default_limits()), bytes)
            assert isinstance(outcome(reader.tree, piece, default_limits()), bytes)
        if len(data) > 20000:
            break


@pytest.mark.parametrize("case", cases("fixtures"))
def test_truncated_development_fixture(case):
    data = read_bytes(*case["file"].split("/"))
    whole = outcome(reader.inspect, data, table(), default_limits())
    for cut in range(0, len(data), 97):
        piece = data[:cut]
        out = outcome(reader.inspect, piece, table(), default_limits())
        assert out.startswith(b'{"refused":') or out == whole
        tree_out = outcome(reader.tree, piece, default_limits())
        assert tree_out.startswith(b'{"refused":') or tree_out.startswith(b'{"entries":')


# --- 6. the order of checks: the multi-fault negatives by name ------------------------------

@needs_bundle
@pytest.mark.parametrize("ident,code", [
    ("multi-duplicate-and-no-document", "entry_name_duplicate"),
    ("multi-unresolved-and-unlisted", "shared_reference_unresolved"),
    ("multi-unsafe-name-and-method", "zip_unsupported_feature"),
    ("multi-wrong-type-and-unlisted-earlier", "examined_field_wrong_type"),
    ("inner-document-without-hash", "examined_field_missing"),
    ("inner-document-twice", "duplicate_name_index"),
    ("multi-disk-number-and-broken-directory", "zip_unsupported_feature"),
    ("zip64-locator", "zip_unsupported_feature"),
    ("zip-multiple-disks", "zip_unsupported_feature"),
    ("zip-data-descriptor", "zip_unsupported_feature"),
    ("zip-entry-comment", "zip_unsupported_feature"),
    ("inner-document-on-unexamined-object", "object_malformed"),
    ("object-without-id", "object_malformed"),
    ("plugins-not-utf8", "manifest_malformed"),
    ("plugins-five-part-version", "manifest_malformed"),
    ("limit-array_elements-over", "array_too_long"),
    ("node-entry-unlisted-data-case", "node_entry_unlisted"),
    ("node-entry-unlisted-data-empty", "node_entry_unlisted"),
    ("node-entry-unlisted-case", "node_entry_unlisted"),
    ("reference-later-inner-document-indexed", "shared_reference_unresolved"),
    ("reference-later-obj-indexed", "shared_reference_unresolved"),
    ("multi-missing-child-and-field", "examined_field_missing"),
    ("empty-archive", "version_entry_missing"),
    ("path-folder-count-too-long", "array_too_long"),
    ("path-folder-count-out-of-range", "count_out_of_range"),
    ("limit-result_bytes-over", "work_limit_exceeded"),
    ("tree-truncated-name", "count_out_of_range"),
    ("tree-truncated-array", "tree_truncated"),
    ("child-count-over-total", "tree_too_many_nodes"),
    ("huge-unused-entry", "entry_too_large"),
])
def test_order_of_checks(ident, code):
    made = load_json("negatives", ident, "made.json")
    data = read_bytes("negatives", ident, "file.ghz")
    with pytest.raises(Refusal) as info:
        reader.inspect(data, table(), limits_of(made))
    assert info.value.code == code == made["expected"]["code"]


@needs_bundle
def test_multi_fault_negatives_are_all_covered_by_name():
    names = {c["id"] for c in bundle_index()["negatives"] if c["id"].startswith("multi-")}
    assert names == {"multi-duplicate-and-no-document", "multi-unresolved-and-unlisted",
                     "multi-unsafe-name-and-method", "multi-wrong-type-and-unlisted-earlier",
                     "multi-disk-number-and-broken-directory", "multi-missing-child-and-field"}


@needs_bundle
@pytest.mark.parametrize("ident,cause", [
    ("multi-missing-child-and-field",
     "object 0 of document  lacks a field its type always stores: obj/CustomValues (child)"),
    ("multi-disk-number-and-broken-directory",
     "entry -1 uses a zip feature Grasshopper 2 files do not use: multiple disks"),
    ("zip-entries-on-disk-differs",
     "entry -1 uses a zip feature Grasshopper 2 files do not use: multiple disks"),
    ("blob-index-gap", "object -1 of document  is not laid out as an object"),
    ("object-count-wrong", "object -1 of document  is not laid out as an object"),
    ("objects-no-indexed", "object -1 of document  is not laid out as an object"),
    ("path-folder-count-too-long", "an array declares 4000001 elements; the limit is 4000000"),
])
def test_causes_the_description_fixes(ident, cause):
    data = read_bytes("negatives", ident, "file.ghz")
    with pytest.raises(Refusal) as info:
        reader.inspect(data, table(), default_limits())
    assert info.value.cause == cause


@needs_bundle
def test_feature_named_for_the_method_case():
    data = read_bytes("negatives", "multi-unsafe-name-and-method", "file.ghz")
    with pytest.raises(Refusal) as info:
        reader.inspect(data, table(), default_limits())
    assert info.value.cause.endswith(": compression method")


@needs_bundle
def test_array_elements_cases_sit_exactly_at_the_limit():
    """bindings.ghz: its longest array has 4 elements, its longest path 10 folders; both are
    checked against array_elements (description 3.5, 3.6 rule 5)."""
    data = read_bytes("boundary", "limit-array_elements-at", "file.ghz")
    at = limits_named("limits/array_elements=10.json")
    assert reader.inspect(data, table(), at) == read_bytes("boundary", "limit-array_elements-at", "expected.json")
    for fn, args in ((reader.inspect, (data, table(), limits_named("limits/array_elements=9.json"))),
                     (reader.tree, (data, limits_named("limits/array_elements=9.json")))):
        with pytest.raises(Refusal) as info:
            fn(*args)
        assert (info.value.code, info.value.cause) == (
            "array_too_long", "an array declares 10 elements; the limit is 9")


@needs_bundle
def test_a_case_once_in_a_bundle_stays():
    names = {c["id"] for c in bundle_index()["negatives"]}
    assert len(names) == 141
    assert {"inner-document-on-unexamined-object", "object-without-id", "plugins-five-part-version",
            "plugins-not-utf8", "zip-data-descriptor", "zip-entry-comment", "zip-multiple-disks",
            "zip64-locator"} <= names
    # bundle v4
    assert {"node-entry-unlisted-data-case", "node-entry-unlisted-data-empty", "node-entry-unlisted-case",
            "reference-later-inner-document-indexed", "reference-later-obj-indexed"} <= names
    read = {c["id"] for c in bundle_index()["boundary"]}
    assert len(read) == 33
    assert {"requirements-65-objects", "requirements-300-objects", "digest-strings-1x4MiB",
            "digest-strings-15x4MiB"} <= read
    # bundle v5: one negative was withdrawn (its bytes are now a case to be read); the rest stayed
    assert "reference-across-lists" not in names
    assert {"reference-enclosing-later", "reference-other-branch", "reference-deeper-earlier",
            "carrier-in-scope-again", "examined-unlisted-key-long", "examined-unlisted-key-long-nonascii",
            "examined-unlisted-item-long", "reference-later-hash-indexed", "reference-unresolved"} <= names
    assert {"reference-enclosing-earlier", "limit-cluster_nesting-under", "limit-shared_references-under",
            "requirements-64-objects"} <= read


# --- bundle v5: the carriers in scope, and a cause of bounded length ------------------------------

UNRESOLVED = (" refers to an inner document that no earlier object of its list or of an enclosing "
              "list stores")
AMBIGUOUS = (" stores an inner document under a hash that an earlier object of its list or of an "
             "enclosing list already stores one under")


@needs_bundle
@pytest.mark.parametrize("ident,code,tail", [
    ("reference-enclosing-later", "shared_reference_unresolved", UNRESOLVED),
    ("reference-other-branch", "shared_reference_unresolved", UNRESOLVED),
    ("reference-deeper-earlier", "shared_reference_unresolved", UNRESOLVED),
    ("reference-unresolved", "shared_reference_unresolved", UNRESOLVED),
    ("reference-later-hash-indexed", "shared_reference_unresolved", UNRESOLVED),
    ("carrier-in-scope-again", "shared_reference_ambiguous", AMBIGUOUS),
    ("reference-ambiguous", "shared_reference_ambiguous", AMBIGUOUS),
])
def test_carriers_in_scope_cases(ident, code, tail):
    data = read_bytes("negatives", ident, "file.ghz")
    with pytest.raises(Refusal) as info:
        reader.inspect(data, table(), default_limits())
    assert info.value.code == code == load_json("negatives", ident, "made.json")["expected"]["code"]
    assert re.fullmatch(r"object [0-9]+ of document (/[0-9]+)*" + re.escape(tail), info.value.cause)


@needs_bundle
def test_a_cluster_bound_to_a_carrier_of_the_enclosing_list_is_read():
    data = read_bytes("boundary", "reference-enclosing-earlier", "file.ghz")
    out = reader.inspect(data, table(), default_limits())
    assert out == read_bytes("boundary", "reference-enclosing-earlier", "expected.json")
    result = json.loads(out)
    across = [o for o in result["objects"]
              if o["inner"] and not o["inner"]["stored"] and o["doc"] != "" and o["inner"]["doc"] == "/4"]
    assert len(across) == 1 and across[0]["doc"].startswith("/7")
    stored = {d["doc"]: d["references"] for d in result["documents"]}
    assert stored["/4"] >= 2


@needs_bundle
def test_the_hand_saved_and_the_lookup_fixtures_are_read():
    wanted = [c for c in bundle_index()["fixtures"] if c["id"].startswith(("hand:", "lookup:"))]
    assert len(wanted) == 8
    for case in wanted:
        assert case["disposition"] == "read", case["id"]
        data = read_bytes(*case["file"].split("/"))
        out = reader.inspect(data, table(), default_limits())
        assert out == read_bytes(*case["expected"].split("/")), case["id"]
        assert json.loads(out)["table_revision"] == "3"
    # a hash-only object in a list below its carrier's: the document it is bound to is not one
    # of its own list (whose path would be the object's `doc` and one index more)
    for ident in ("hand:h4-clusters.ghz", "lookup:enclosing-carrier-first", "lookup:three-places"):
        case = [c for c in wanted if c["id"] == ident][0]
        result = json.loads(read_bytes(*case["expected"].split("/")))
        assert any(o["inner"] and not o["inner"]["stored"]
                   and o["inner"]["doc"].rsplit("/", 1)[0] != o["doc"]
                   for o in result["objects"]), ident
    # the same hash carried twice where neither carrier is in scope at the other: two documents
    case = [c for c in wanted if c["id"] == "lookup:deep-gives"][0]
    result = json.loads(read_bytes(*case["expected"].split("/")))
    assert all(d["references"] == 1 for d in result["documents"])


def _long_name_of(ident, kind):
    """The long name a made case added, found in the tree form: (its text, whether it has an index)."""
    data = read_bytes("negatives", ident, "file.ghz")
    stack = [json.loads(reader.tree(data, default_limits()))["entries"][1]["node"]]
    found = []
    while stack:
        node = stack.pop()
        stack.extend(node["nodes"])
        for item in node["items"]:
            if kind == "key" and item["name"] == "Key" and len(item["value"].encode("utf-8")) > 480:
                found.append((item["value"], False))
            if kind == "item" and len(item["name"].encode("utf-8")) > 480:
                found.append((item["name"], item["index"] != -1))
    assert len(found) == 1
    return found[0]


@needs_bundle
@pytest.mark.parametrize("ident,kind,lead", [
    ("examined-unlisted-key-long", "key", "obj/CustomValues | key:"),
    ("examined-unlisted-key-long-nonascii", "key", "obj/CustomValues | key:"),
    ("examined-unlisted-item-long", "item", "obj | "),
])
def test_a_long_field_is_cut_in_the_cause(ident, kind, lead):
    name, indexed = _long_name_of(ident, kind)
    whole = (lead + name + ("[*]" if indexed else "")).encode("utf-8")
    assert len(whole) > 512
    kept = whole[:512]
    while True:                              # the longest run of whole characters within 512 bytes
        try:
            kept = kept.decode("utf-8")
            break
        except UnicodeDecodeError:
            kept = kept[:-1]
    data = read_bytes("negatives", ident, "file.ghz")
    with pytest.raises(Refusal) as info:
        reader.inspect(data, table(), default_limits())
    assert info.value.code == "examined_field_unexpected"
    assert info.value.cause.endswith(": %s…(%d bytes)" % (kept, len(whole)))
    assert re.fullmatch(r"object [0-9]+ of document  stores a field its type is not known to store: .*",
                        info.value.cause, re.S)
    if ident == "examined-unlisted-key-long":
        assert info.value.cause.endswith("key:" + "k" * 489 + "…(623 bytes)")
    if ident == "examined-unlisted-key-long-nonascii":
        assert len(kept.encode("utf-8")) == 511 and info.value.cause.endswith("…(625 bytes)")


# --- bundle v4: bounded (cli.md) ----------------------------------------------------------

def _stored_texts_of(ident, name):
    """The texts of the String[] item `name` in a case's Document.root, read here from the
    entry's bytes with nothing of the reader: (their number, the digest the tree form gives)."""
    import hashlib
    import io
    import zipfile
    import helpers as h
    with zipfile.ZipFile(io.BytesIO(read_bytes("boundary", ident, "file.ghz"))) as z:
        root = z.read("Document.root")
    head = h.text(name) + h.i32(-1) + h.i32(-h.STRING)
    assert root.count(head) == 1
    pos = root.index(head) + len(head)
    count = int.from_bytes(root[pos:pos + 4], "little")
    pos += 4
    digest = hashlib.sha256()
    for k in range(count):
        length, pos = h._read_len(root, pos)
        text = root[pos:pos + length].decode("utf-8")
        pos += length
        digest.update(("\n" if k else "").encode() + json.dumps(text, ensure_ascii=False).encode("utf-8"))
    return count, digest.hexdigest()


@needs_bundle
@pytest.mark.parametrize("ident", ["digest-strings-1x4MiB", "digest-strings-15x4MiB"])
def test_a_long_array_of_long_texts_is_digested_within_the_ceiling(ident, tmp_path):
    import scale_probe
    count, digest = _stored_texts_of(ident, "Zz")
    assert count == 65
    path = bundle_path("boundary", ident, "file.ghz")
    limits = bundle_path("contract", "limits.json")
    tbl = bundle_path("contract", "examined-types-table.json")
    for command in (["tree", path, "--limits", limits], ["inspect", path, "--table", tbl, "--limits", limits]):
        out_path = str(tmp_path / "out.bin")
        code, elapsed, peak, _working, size, _head, err, in_job = scale_probe.run(command, out_path)
        assert (code, err) == (0, b""), err[-300:]
        with open(out_path, "rb") as f:
            out = f.read()
        if command[0] == "tree":
            root = json.loads(out)["entries"][1]["node"]
            value = [i for i in root["items"] if i["name"] == "Zz"][0]["value"]
            assert value == {"count": 65, "sha256": digest}
            assert out == reader.tree(read_bytes("boundary", ident, "file.ghz"), default_limits())
        else:
            assert out == read_bytes("boundary", ident, "expected.json")
        assert elapsed < 20 and size <= 33554432
        if in_job:                      # Windows: the command ran in a job of 268,435,456 bytes
            assert peak is not None and peak < scale_probe.CEILING // 2, peak


@needs_bundle
@pytest.mark.parametrize("ident,objects", [("requirements-65-objects", 65), ("requirements-300-objects", 300)])
def test_a_plug_in_with_many_object_ids(ident, objects):
    data = read_bytes("boundary", ident, "file.ghz")
    result = json.loads(reader.inspect(data, table(), default_limits()))
    listed = result["manifests"]["requirements"][0]["objects"]
    assert len(listed) == objects
    tree = json.loads(reader.tree(data, default_limits()))
    entry = [e for e in tree["entries"] if e["name"] == "Requirements.root"][0]
    value = [i for i in entry["node"]["nodes"][0]["items"] if i["name"] == "objects"][0]["value"]
    import hashlib
    joined = "\n".join('"%s"' % o for o in listed).encode("utf-8")
    assert value == {"count": objects, "sha256": hashlib.sha256(joined).hexdigest()}
