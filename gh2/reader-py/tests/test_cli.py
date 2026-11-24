"""The command line (contract/cli.md): exit codes 0, 3 and 2, and the exact bytes on stdout."""

import json
import os
import subprocess
import sys

import pytest

import helpers as h
from helpers import Member
from conftest import PACKAGE_ROOT, bundle_path, needs_bundle, read_bytes
import rook_gh2_reader as reader
from rook_gh2_reader import _canon

import test_inspect as ti


def run(*args, cwd=PACKAGE_ROOT):
    env = dict(os.environ)
    env.pop("PYTHONPATH", None)
    p = subprocess.run([sys.executable, "-m", "rook_gh2_reader"] + [str(a) for a in args],
                       cwd=cwd, env=env, capture_output=True, timeout=120)
    return p.returncode, p.stdout, p.stderr


@pytest.fixture()
def files(tmp_path):
    good = h.ghz(h.document([h.panel(0), ti.listen(1)]), reqs=h.requirements())
    bad = h.ghz(h.document([h.panel(0), ti.listen(1, [h.int32("DependencyIndex", 0), h.int32("Zzz", 1)])]))
    paths = {
        "good": tmp_path / "good.ghz", "bad": tmp_path / "bad.ghz", "junk": tmp_path / "junk.ghz",
        "table": tmp_path / "table.json", "limits": tmp_path / "limits.json",
    }
    paths["good"].write_bytes(good)
    paths["bad"].write_bytes(bad)
    paths["junk"].write_bytes(b"this is not a zip archive at all")
    paths["table"].write_text(json.dumps(ti.TABLE), encoding="utf-8")
    paths["limits"].write_text(json.dumps(h.limits()), encoding="utf-8")
    paths["tmp"] = tmp_path
    paths["good_bytes"] = good
    paths["bad_bytes"] = bad
    return paths


def test_inspect_prints_the_result(files):
    code, out, err = run("inspect", files["good"], "--table", files["table"], "--limits", files["limits"])
    assert (code, err) == (0, b"")
    assert out == reader.inspect(files["good_bytes"], ti.TABLE, h.limits())
    assert not out.endswith(b"\n") and b"\r" not in out
    assert json.loads(out)["schema"] == "rook.gh2.inspection/1"


def test_tree_prints_the_tree(files):
    code, out, err = run("tree", files["good"], "--limits", files["limits"])
    assert (code, err) == (0, b"")
    assert out == reader.tree(files["good_bytes"], h.limits())
    assert out.startswith(b'{"entries":[')


def test_a_refusal_is_exit_3(files):
    code, out, err = run("inspect", files["bad"], "--table", files["table"], "--limits", files["limits"])
    assert (code, err) == (3, b"")
    assert out == (b'{"refused":{"cause":"object 1 of document  stores a field its type is not known to '
                   b'store: obj | Zzz","code":"examined_field_unexpected"}}')
    # `tree` does not judge objects: the same file is read
    code, out, err = run("tree", files["bad"], "--limits", files["limits"])
    assert (code, err) == (0, b"")
    code, out, err = run("tree", files["junk"], "--limits", files["limits"])
    assert (code, err) == (3, b"")
    assert out == b'{"refused":{"cause":"no zip end record was found","code":"not_a_zip"}}'
    code, out, err = run("inspect", files["junk"], "--table", files["table"], "--limits", files["limits"])
    assert (code, out, err) == (3, b'{"refused":{"cause":"no zip end record was found","code":"not_a_zip"}}', b"")


def test_arguments_are_accepted_in_the_order_shown_only(files):
    t, l, g = files["table"], files["limits"], files["good"]
    for args in (["inspect", "--limits", l, "--table", t, g],
                 ["inspect", "--table", t, g, "--limits", l],
                 ["inspect", g, "--limits", l, "--table", t],
                 ["inspect", "--table", t, "--limits", l, g],
                 ["tree", "--limits", l, g],
                 ["--limits", l, "tree", g]):
        code, out, err = run(*args)
        assert code == 2, args
        assert out == b"" and _is_one_line(err), args


def test_an_output_over_result_bytes_is_refused_and_nothing_of_it_is_printed(files):
    whole = reader.inspect(files["good_bytes"], ti.TABLE, h.limits())
    tree = reader.tree(files["good_bytes"], h.limits())
    assert len(tree) > len(whole)
    at = files["tmp"] / "at.json"
    at.write_text(json.dumps(h.limits(result_bytes=len(whole))), encoding="utf-8")
    under = files["tmp"] / "under.json"
    under.write_text(json.dumps(h.limits(result_bytes=len(whole) - 1)), encoding="utf-8")
    # the revision is the same length in all three files, so the result's length is the same
    code, out, err = run("inspect", files["good"], "--table", files["table"], "--limits", at)
    assert (code, out, err) == (0, whole, b"")
    code, out, err = run("inspect", files["good"], "--table", files["table"], "--limits", under)
    assert (code, err) == (3, b"")
    assert out == ('{"refused":{"cause":"the file exceeds the limit result_bytes of %d","code":"work_limit_exceeded"}}'
                   % (len(whole) - 1)).encode()
    # the tree is longer than the inspection result: refused under the limit that reads `inspect`
    code, out, err = run("tree", files["good"], "--limits", at)
    assert (code, err) == (3, b"")
    assert out == ('{"refused":{"cause":"the file exceeds the limit result_bytes of %d","code":"work_limit_exceeded"}}'
                   % len(whole)).encode()


def test_the_output_does_not_depend_on_name_location_or_directory(files, tmp_path):
    other = tmp_path / "deep" / "er"
    other.mkdir(parents=True)
    copy = other / "renamed.bin"
    copy.write_bytes(files["good_bytes"])
    a = run("inspect", files["good"], "--table", files["table"], "--limits", files["limits"])
    b = run("inspect", copy, "--table", files["table"], "--limits", files["limits"])
    assert a == b and a[0] == 0
    if os.path.splitdrive(str(copy))[0].lower() == os.path.splitdrive(PACKAGE_ROOT)[0].lower():
        relative = os.path.relpath(str(copy), PACKAGE_ROOT)
        assert run("inspect", relative, "--table", files["table"], "--limits", files["limits"]) == a
    t = run("tree", files["good"], "--limits", files["limits"])
    assert t == run("tree", copy, "--limits", files["limits"]) and t[0] == 0


def _is_one_line(err):
    return err.endswith(b"\n") and err.count(b"\n") == 1 and len(err.strip()) > 0


def test_the_command_could_not_run_is_exit_2(files):
    t, l, g = files["table"], files["limits"], files["good"]
    missing = files["tmp"] / "missing"
    not_json = files["tmp"] / "not.json"
    not_json.write_bytes(b"{ not json")
    wrong_shape = files["tmp"] / "shape.json"
    wrong_shape.write_text(json.dumps({"revision": "1"}), encoding="utf-8")
    bad_limit = files["tmp"] / "badlimit.json"
    bad_limit.write_text(json.dumps(h.limits(node_depth=-1)), encoding="utf-8")
    float_limit = files["tmp"] / "floatlimit.json"
    float_limit.write_text(json.dumps(h.limits()).replace('"node_depth": {"value": 64}', '"node_depth": {"value": 64.0}'),
                           encoding="utf-8")
    assert "64.0" in float_limit.read_text(encoding="utf-8")
    not_utf8 = files["tmp"] / "latin.json"
    not_utf8.write_bytes(json.dumps(h.limits()).replace("test", "tést").encode("latin-1"))

    def variant(name, old, new, source=None):
        text = json.dumps(h.limits() if source is None else source)
        assert text.count(old) == 1, (name, old)
        path = files["tmp"] / name
        path.write_text(text.replace(old, new), encoding="utf-8")
        return path

    depth = '"node_depth": {"value": 64}'
    exponent_limit = variant("exponent.json", depth, '"node_depth": {"value": 1e2}')
    capital_exponent = variant("exponent2.json", depth, '"node_depth": {"value": 1E2}')
    minus_zero = variant("minuszero.json", depth, '"node_depth": {"value": -0}')
    too_large = variant("toolarge.json", depth, '"node_depth": {"value": 9007199254740992}')
    true_limit = variant("true.json", depth, '"node_depth": {"value": true}')
    string_limit = variant("string.json", depth, '"node_depth": {"value": "64"}')
    unknown_name = variant("unknown.json", depth, depth + ', "node_width": {"value": 64}')
    seventeen = variant("seventeen.json", ', "result_bytes": {"value": 16777216}', "")
    twice_name = variant("twice.json", depth, depth + ", " + depth)
    twice_value = variant("twicevalue.json", depth, '"node_depth": {"value": 64, "value": 64}')
    twice_revision = variant("twicerevision.json", '"revision": "test"', '"revision": "test", "revision": "test"')
    twice_ignored = variant("twiceignored.json", depth, '"node_depth": {"value": 64, "note": 1, "note": 2}')
    twice_in_table = variant("twicetable.json", '"revision": "tt"', '"revision": "tt", "revision": "tt"', ti.TABLE)
    not_an_object = files["tmp"] / "array.json"
    not_an_object.write_text("[1, 2]", encoding="utf-8")
    with_mark = files["tmp"] / "bom.json"
    with_mark.write_bytes(b"\xef\xbb\xbf" + json.dumps(h.limits()).encode("utf-8"))
    for bad in (exponent_limit, capital_exponent, minus_zero, too_large, true_limit, string_limit, unknown_name,
                seventeen, twice_name, twice_value, twice_revision, twice_ignored, not_an_object, with_mark):
        for args in (["inspect", g, "--table", t, "--limits", bad], ["tree", g, "--limits", bad]):
            code, out, err = run(*args)
            assert (code, out) == (2, b""), (bad.name, args)
            assert _is_one_line(err), (bad.name, err)
    # a table file: a member name twice in any one object, however deep; and the shapes
    # cli.md lists as not valid
    kind = '"type_id": "%s", "kind": "listen"' % ti.LISTEN
    twice_in_type = variant("twicetype.json", kind, kind + ', "kind": "listen"', ti.TABLE)
    nomen = '"path": "obj/Nomen", "multiplicity": "one"'
    twice_in_child = variant("twicechild.json", nomen, nomen + ', "multiplicity": "one"', ti.TABLE)
    access = '"name": "Access", "indexed": false'
    twice_in_field = variant("twicefield.json", access, access + ', "indexed": false', ti.TABLE)
    twice_unused = variant("twiceunused.json", '"revision": "tt"', '"revision": "tt", "rules": 1, "rules": 2', ti.TABLE)
    star = '"path": "obj/Parameters/i[*]", "multiplicity": "indexed"'
    star_one = variant("starone.json", star, '"path": "obj/Parameters/i[*]", "multiplicity": "one"', ti.TABLE)
    plain_indexed = variant("plainindexed.json", nomen, '"path": "obj/Nomen", "multiplicity": "indexed"', ti.TABLE)
    created = '"name": "CreatedBy", "indexed": false, "channel": "keyed-bag", "typ": [10], "value_types": ["String"]'
    key_indexed = variant("keyindexed.json", created, created.replace('"indexed": false', '"indexed": true'), ti.TABLE)
    no_types = variant("notypes.json", created, created.replace('["String"]', "[]"), ti.TABLE)
    no_typ = variant("notyp.json", created, created.replace("[10]", "[]"), ti.TABLE)
    # bundle v4: listed twice
    type_twice = variant("typetwice.json", created, created.replace('["String"]', '["String", "String"]'), ti.TABLE)
    typ_twice = variant("typtwice.json", created, created.replace("[10]", "[10, 10]"), ti.TABLE)
    walked = '"traversed_children": ["obj/InnerDocument"]'
    traversed_twice = variant("traversedtwice.json", walked,
                              '"traversed_children": ["obj/InnerDocument", "obj/InnerDocument"]', ti.TABLE)
    child_and_traversed = variant("childandtraversed.json", walked,
                                  '"traversed_children": ["obj/InnerDocument", "obj/CustomValues"]', ti.TABLE)
    # a member name twice inside members a reader does not use, at any depth
    deep_unused = variant("deepunused.json", '"revision": "tt"',
                          '"revision": "tt", "rules": [{"id": "E-1", "note": {"a": 1, "a": 2}}]', ti.TABLE)
    deep_unused_limits = variant("deepunusedlimits.json", depth,
                                 '"node_depth": {"value": 64, "note": [{"x": 1, "x": 1}]}')
    for args in (["inspect", g, "--table", t, "--limits", deep_unused_limits], ["tree", g, "--limits", deep_unused_limits]):
        code, out, err = run(*args)
        assert (code, out) == (2, b"") and _is_one_line(err), args
    for bad in (twice_in_table, twice_in_type, twice_in_child, twice_in_field, twice_unused, star_one,
                plain_indexed, key_indexed, no_types, no_typ, type_twice, typ_twice, traversed_twice,
                child_and_traversed, deep_unused):
        code, out, err = run("inspect", g, "--table", bad, "--limits", l)
        assert (code, out) == (2, b""), bad.name
        assert _is_one_line(err), (bad.name, err)
    # bundle v5: a child path that lies below a traversed child
    import copy
    below = copy.deepcopy(ti.TABLE)
    assert below["types"][-1]["traversed_children"] == ["obj/InnerDocument"]
    below["types"][-1]["children"].append({"path": "obj/InnerDocument/Objects", "multiplicity": "optional", "fields": []})
    below_path = files["tmp"] / "belowtraversed.json"
    below_path.write_text(json.dumps(below), encoding="utf-8")
    code, out, err = run("inspect", g, "--table", below_path, "--limits", l)
    assert (code, out) == (2, b"") and _is_one_line(err), err
    beside = copy.deepcopy(ti.TABLE)
    beside["types"][-1]["children"].append({"path": "obj/InnerDocuments/Objects", "multiplicity": "optional", "fields": []})
    beside_path = files["tmp"] / "besidetraversed.json"
    beside_path.write_text(json.dumps(beside), encoding="utf-8")
    assert run("inspect", g, "--table", beside_path, "--limits", l)[0] == 0
    # members a reader does not use, once each, are fine
    unused = variant("unused.json", '"revision": "tt"', '"revision": "tt", "rules": [1], "gh2_build": "x"', ti.TABLE)
    assert run("inspect", g, "--table", unused, "--limits", l)[0] == 0
    # a `typ` member on a `store` field is ignored, whatever it is
    store_typ = variant("storetyp.json", access, access + ', "typ": [5, 5]', ti.TABLE)
    assert run("inspect", g, "--table", store_typ, "--limits", l)[0] == 0
    # the largest value there is, and members a reader does not use, are fine
    largest = variant("largest.json", depth, '"node_depth": {"value": 9007199254740991, "note": "n", "tight": true}')
    assert run("tree", g, "--limits", largest)[0] == 0

    attempts = [
        [],
        ["inspect"],
        ["frobnicate", g, "--limits", l],
        ["inspect", g],
        ["inspect", g, "--table", t],
        ["inspect", g, "--limits", l],
        ["inspect", "--table", t, "--limits", l],
        ["inspect", g, g, "--table", t, "--limits", l],
        ["inspect", g, "--table", t, "--limits", l, "--verbose"],
        ["inspect", g, "--table", t, "--limits"],
        ["inspect", g, "--table", t, "--table", t, "--limits", l],
        ["tree", g],
        ["tree", g, "--table", t, "--limits", l],
        ["tree", "--limits", l],
        ["inspect", missing, "--table", t, "--limits", l],
        ["inspect", files["tmp"], "--table", t, "--limits", l],
        ["tree", missing, "--limits", l],
        ["inspect", g, "--table", missing, "--limits", l],
        ["inspect", g, "--table", t, "--limits", missing],
        ["inspect", g, "--table", not_json, "--limits", l],
        ["inspect", g, "--table", t, "--limits", not_json],
        ["inspect", g, "--table", wrong_shape, "--limits", l],
        ["inspect", g, "--table", t, "--limits", wrong_shape],
        ["inspect", g, "--table", t, "--limits", bad_limit],
        ["inspect", g, "--table", t, "--limits", float_limit],
        ["inspect", g, "--table", t, "--limits", not_utf8],
        ["inspect", g, "--table", l, "--limits", l],
        ["tree", g, "--limits", t],
    ]
    for args in attempts:
        code, out, err = run(*args)
        assert code == 2, args
        assert out == b"", args
        assert _is_one_line(err), (args, err)


def test_result_bytes_does_not_bound_a_refusal(files):
    zero = files["tmp"] / "zero.json"
    zero.write_text(json.dumps(h.limits(result_bytes=0)), encoding="utf-8")
    not_a_zip = b'{"refused":{"cause":"no zip end record was found","code":"not_a_zip"}}'
    assert run("tree", files["junk"], "--limits", zero) == (3, not_a_zip, b"")
    assert run("inspect", files["junk"], "--table", files["table"], "--limits", zero) == (3, not_a_zip, b"")
    code, out, err = run("inspect", files["bad"], "--table", files["table"], "--limits", zero)
    assert (code, err) == (3, b"")
    assert json.loads(out)["refused"]["code"] == "examined_field_unexpected"
    over = b'{"refused":{"cause":"the file exceeds the limit result_bytes of 0","code":"work_limit_exceeded"}}'
    assert run("tree", files["good"], "--limits", zero) == (3, over, b"")
    assert run("inspect", files["good"], "--table", files["table"], "--limits", zero) == (3, over, b"")


def test_a_limits_file_changes_the_outcome(files):
    small = files["tmp"] / "small.json"
    small.write_text(json.dumps(h.limits(total_nodes=3)), encoding="utf-8")
    code, out, err = run("tree", files["good"], "--limits", small)
    assert (code, err) == (3, b"")
    assert out == b'{"refused":{"cause":"the file holds more than 3 nodes","code":"tree_too_many_nodes"}}'


@needs_bundle
def test_bundle_files_through_the_command_line():
    t = bundle_path("contract", "examined-types-table.json")
    l = bundle_path("contract", "limits.json")
    index = json.loads(read_bytes("index.json"))
    read = [c for c in index["fixtures"] if c["disposition"] == "read"][:2]
    refuse = [c for c in index["fixtures"] if c["disposition"] == "refuse"][:1]
    for case, exit_code in [(c, 0) for c in read] + [(c, 3) for c in refuse]:
        code, out, err = run("inspect", bundle_path(*case["file"].split("/")), "--table", t, "--limits", l)
        assert (code, err) == (exit_code, b"")
        assert out == read_bytes(*case["expected"].split("/"))
    for ident in ("huge-unused-entry", "multi-unsafe-name-and-method", "limit-total_work-over", "plugins-bad-line",
                  "limit-result_bytes-over", "path-folder-count-too-long", "plugins-stray-carriage-return"):
        made = json.loads(read_bytes("negatives", ident, "made.json"))
        name = made["expected"]["limits"]
        lim = l if name == "limits.json" else bundle_path("limits", name)
        code, out, err = run("inspect", bundle_path("negatives", ident, "file.ghz"), "--table", t, "--limits", lim)
        assert (code, err) == (3, b"")
        assert json.loads(out)["refused"]["code"] == made["expected"]["code"]
        assert out == _canon.dumps(json.loads(out))
    for ident in ("limit-total_work-at", "manifest-both-agree"):
        made = json.loads(read_bytes("boundary", ident, "made.json"))
        name = made["expected"]["limits"]
        lim = l if name == "limits.json" else bundle_path("limits", name)
        code, out, err = run("inspect", bundle_path("boundary", ident, "file.ghz"), "--table", t, "--limits", lim)
        assert (code, err) == (0, b"")
        assert out == read_bytes("boundary", ident, "expected.json")
        code, out, err = run("tree", bundle_path("boundary", ident, "file.ghz"), "--limits", lim)
        assert (code, err) == (0, b"") and out.startswith(b'{"entries":[')
    # read by `inspect`, and its tree refused under the same limits file
    ident = "limit-result_bytes-inspect-at"
    made = json.loads(read_bytes("boundary", ident, "made.json"))
    lim = bundle_path("limits", made["expected"]["limits"])
    code, out, err = run("inspect", bundle_path("boundary", ident, "file.ghz"), "--table", t, "--limits", lim)
    assert (code, err) == (0, b"") and out == read_bytes("boundary", ident, "expected.json")
    code, out, err = run("tree", bundle_path("boundary", ident, "file.ghz"), "--limits", lim)
    assert (code, err) == (3, b"")
    assert json.loads(out)["refused"]["code"] == made["expected"]["tree_code"] == "work_limit_exceeded"
    assert json.loads(out)["refused"]["cause"] == "the file exceeds the limit result_bytes of 6788"


def test_importing_the_package_pulls_in_only_the_standard_library():
    probe = (
        "import sys, os, sysconfig\n"
        "before = set(sys.modules)\n"
        "import rook_gh2_reader, rook_gh2_reader.__main__\n"
        "stdlib = os.path.normcase(sysconfig.get_paths()['stdlib'])\n"
        "bad = []\n"
        "for name in sorted(set(sys.modules) - before):\n"
        "    if name.split('.')[0] == 'rook_gh2_reader':\n"
        "        continue\n"
        "    if name.split('.')[0] in sys.stdlib_module_names:\n"
        "        continue\n"
        "    bad.append(name)\n"
        "print(bad)\n"
    )
    env = dict(os.environ)
    env.pop("PYTHONPATH", None)
    p = subprocess.run([sys.executable, "-c", probe], cwd=PACKAGE_ROOT, env=env, capture_output=True, timeout=120)
    assert p.returncode == 0, p.stderr
    assert p.stdout.strip() == b"[]"
