"""Tests of rook_gh2_support.containment.is_contained (Windows). They build their own small trees under a temporary
folder from gh2/contracts/containment-cases.json and need no other fixture.

The independent answers they compare with:
  - where a path really is: every file a case creates holds its own real location as text, so reading the file
    THROUGH the given path says which real file was reached, without asking is_contained;
  - for a missing leaf: after the answer, a sentinel file is created at the given path and the candidate real folders
    are listed directly to see which one received it;
  - for an existing path: the operating system's final path for a handle on it (os.path.realpath, strict).
"""
import json
import os
import shutil
import sys
import tempfile

import pytest

if sys.platform != "win32":
    pytest.skip("containment is specified for Windows paths", allow_module_level=True)

import _winapi

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
with open(os.path.join(os.path.dirname(os.path.dirname(HERE)), "contracts", "containment-cases.json"), encoding="utf-8") as fh:
    SPEC = json.load(fh)
CASES, LITERAL = SPEC["cases"], SPEC["literal_cases"]


def real(base, rel):
    return os.path.join(base, *rel.split("/")) if rel else base


def given(base, rel, prefix=""):
    """The path as the case gives it: separators kept as written (a trailing one included), `..` not collapsed."""
    return prefix + base + "\\" + rel.replace("/", "\\")


def build(base, steps):
    for s in steps:
        if "dir" in s:
            os.makedirs(real(base, s["dir"]), exist_ok=True)
        elif "file" in s:
            p = real(base, s["file"])
            os.makedirs(os.path.dirname(p), exist_ok=True)
            with open(p, "w", encoding="utf-8") as fh:
                fh.write(s["file"])                       # its own real location, relative to the base
        elif "junction" in s:
            _winapi.CreateJunction(real(base, s["junction"]["to"]), real(base, s["junction"]["at"]))
        elif "remove" in s:
            shutil.rmtree(real(base, s["remove"]))
        else:
            raise AssertionError("unknown build step %r" % (s,))


@pytest.fixture()
def base():
    d = os.path.realpath(tempfile.mkdtemp(prefix="rook-contain-"))
    try:
        yield d
    finally:
        # remove junctions first so that nothing outside the folder is ever touched through one
        for root, dirs, _ in os.walk(d, topdown=True):
            for name in list(dirs):
                p = os.path.join(root, name)
                if os.path.isjunction(p) if hasattr(os.path, "isjunction") else False:
                    os.rmdir(p)
                    dirs.remove(name)
        shutil.rmtree(d, ignore_errors=True)


def same(a, b):
    return os.path.normcase(a.rstrip("\\")) == os.path.normcase(b.rstrip("\\"))


def assert_expect(got, expect, base, case_id):
    assert got["contained"] is expect["contained"], "%s: contained" % case_id
    assert got["reason"] == expect["reason"], "%s: reason" % case_id
    for key in ("resolved_path", "resolved_ancestor"):
        if expect[key] is None:
            assert got[key] is None, "%s: %s" % (case_id, key)
        else:
            want = real(base, expect[key])
            assert got[key] is not None and same(got[key], want), "%s: %s is %r, the case says %r" % (case_id, key, got[key], want)
            assert got[key][len(base):].lstrip("\\").split("\\") == expect[key].split("/"), "%s: %s keeps the real spelling of each segment" % (case_id, key)
    if "resolved_root" in expect:
        assert same(got["resolved_root"], real(base, expect["resolved_root"])), "%s: resolved_root" % case_id


@pytest.mark.parametrize("case", CASES, ids=[c["id"] for c in CASES])
def test_tree_case(case, base):
    from rook_gh2_support.containment import is_contained
    build(base, case["build"])
    path = given(base, case["path"], case.get("path_prefix", ""))
    root = given(base, case["root"], case.get("root_prefix", ""))
    got = is_contained(path, root)
    assert_expect(got, case["expect"], base, case["id"])

    # independent answer 1: an existing file says where it really is
    if case["expect"]["resolved_path"] is not None and os.path.isfile(path):
        with open(path, encoding="utf-8") as fh:
            assert fh.read() == case["expect"]["resolved_path"], "the file reached through the given path is not the one the case names"
        # independent answer 2: the operating system's final path for a handle
        assert same(os.path.realpath(path, strict=True).removeprefix("\\\\?\\"), got["resolved_path"])

    # independent answer 3: for a missing leaf, create a sentinel there and see which real folder received it
    if "sentinel" in case:
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "w", encoding="utf-8") as fh:
            fh.write("sentinel")
        leaf = os.path.basename(path)
        received = [c for c in case["sentinel"]["candidates"] if os.path.isfile(os.path.join(real(base, c), leaf))]
        assert received == [case["sentinel"]["candidates"][0]], "the sentinel landed in %r" % (received,)
        assert same(os.path.dirname(got["resolved_path"]), real(base, received[0])), "resolved_path is not where the sentinel landed"

    if "then" in case:
        build(base, case["then"])
        again = is_contained(path, root)
        assert_expect(again, case["expect_after"], base, case["id"] + " (after the swap)")
        with open(path, encoding="utf-8") as fh:
            assert fh.read() == case["expect_after"]["resolved_path"]


@pytest.mark.parametrize("case", LITERAL, ids=[c["id"] for c in LITERAL])
def test_literal_case(case):
    from rook_gh2_support.containment import is_contained
    if case["id"] == "ancestor-exists-but-cannot-be-opened":
        try:
            os.listdir(r"C:\System Volume Information")
            pytest.skip("this user can open C:\\System Volume Information: the case cannot be made here")
        except PermissionError:
            pass
        except FileNotFoundError:
            pytest.skip("C:\\System Volume Information does not exist here")
    if case["id"] == "ancestor-absent-not-refused" and os.path.exists(r"C:\rook-no-such-folder-9f3a"):
        pytest.skip("the folder the case needs to be absent exists")
    got = is_contained(case["path"], case["root"])
    assert got["contained"] is case["expect"]["contained"]
    assert got["reason"] == case["expect"]["reason"]


def test_the_two_ancestor_cases_differ_for_the_stated_reason():
    """An ancestor that exists and refuses to be opened must not be treated like one that is absent."""
    from rook_gh2_support.containment import is_contained
    try:
        os.listdir(r"C:\System Volume Information")
        pytest.skip("this user can open C:\\System Volume Information")
    except PermissionError:
        pass
    except FileNotFoundError:
        pytest.skip("no such folder here")
    refused = is_contained(r"C:\System Volume Information\rook-test\f.txt", "C:\\")
    absent = is_contained(r"C:\rook-no-such-folder-9f3a\f.txt", "C:\\")
    assert (refused["contained"], refused["reason"], refused["resolved_ancestor"]) == (False, "ancestor-not-openable", None)
    assert (absent["contained"], absent["reason"]) == (True, "inside")
    assert same(absent["resolved_ancestor"], "C:\\")


def test_case_sensitive_folder(base):
    """Step 4: in a folder marked case-sensitive, `Sub` and `sub` are different folders. Skipped by name where the
    machine cannot mark a folder (the report then lists case-sensitive folders as not covered)."""
    import subprocess
    from rook_gh2_support.containment import is_contained
    root = os.path.join(base, "root")
    os.makedirs(root)
    p = subprocess.run(["fsutil", "file", "setCaseSensitiveInfo", root, "enable"], capture_output=True, text=True)
    if p.returncode != 0:
        pytest.skip("case-sensitive folders cannot be set on this machine: " + (p.stdout + p.stderr).strip()[:120])
    os.makedirs(os.path.join(root, "Sub"))
    with open(os.path.join(root, "Sub", "f.txt"), "w") as fh:
        fh.write("x")
    hit = is_contained(os.path.join(root, "Sub", "f.txt"), root)
    miss = is_contained(os.path.join(root, "sub", "f.txt"), root)
    assert hit["contained"] is True and same(hit["resolved_ancestor"], os.path.join(root, "Sub", "f.txt"))
    assert miss["contained"] is True and same(miss["resolved_ancestor"], root), "in a case-sensitive folder `sub` does not exist: the ancestor is the root"


def test_two_folders_that_differ_only_by_case_are_two_folders(base):
    """In a case-sensitive folder `Trusted` and `trusted` are different folders. Trusting one must not admit the
    other: the answer compares the names the operating system reports, not their lower-case forms. The file reached
    through each path says which real folder it is in (independent of is_contained)."""
    import subprocess
    from rook_gh2_support.containment import is_contained
    parent = os.path.join(base, "parent")
    os.makedirs(parent)
    p = subprocess.run(["fsutil", "file", "setCaseSensitiveInfo", parent, "enable"], capture_output=True, text=True)
    if p.returncode != 0:
        pytest.skip("case-sensitive folders cannot be set on this machine: " + (p.stdout + p.stderr).strip()[:120])
    for name in ("Trusted", "trusted"):
        os.makedirs(os.path.join(parent, name))
        with open(os.path.join(parent, name, "f.txt"), "w", encoding="utf-8") as fh:
            fh.write(name)
    assert sorted(os.listdir(parent)) == ["Trusted", "trusted"], "the machine did not make two folders"
    root = os.path.join(parent, "Trusted")
    inside = is_contained(os.path.join(parent, "Trusted", "f.txt"), root)
    other = is_contained(os.path.join(parent, "trusted", "f.txt"), root)
    other_new = is_contained(os.path.join(parent, "trusted", "new.txt"), root)
    with open(os.path.join(parent, "trusted", "f.txt"), encoding="utf-8") as fh:
        assert fh.read() == "trusted", "the path really does lead into the other folder"
    assert (inside["contained"], inside["reason"]) == (True, "inside")
    assert (other["contained"], other["reason"]) == (False, "outside"), "a folder that differs only by case was taken for the trusted one"
    assert (other_new["contained"], other_new["reason"]) == (False, "outside")
    assert other["resolved_path"].split("\\")[-2] == "trusted"


def test_check_slot_containment_n1_and_fail_closed_rules(base):
    from rook_gh2_support.containment import check_slot_containment
    trusted = os.path.join(base, "trusted")
    untrusted = os.path.join(base, "untrusted")
    doc_dir = os.path.join(trusted, "models")
    os.makedirs(doc_dir)
    os.makedirs(untrusted)

    # N1 missing relative file inside trusted root is admitted via deepest existing ancestor.
    rel_inside = {"folders": [".", "missing_sub"], "file": "p", "extension": ".ghz"}
    got = check_slot_containment({"relative": rel_inside, "absolute": None},
                                 {"kind": "file", "directory": doc_dir}, [trusted])
    assert got["contained"] is True
    assert got["reason"] == "contained"
    assert got["materialized"]["relative"] == os.path.join(doc_dir, "missing_sub", "p.ghz")
    assert got["forms"]["relative"]["contained"] is True

    # Missing relative path escaping outside trusted root is refused even when absolute is inside trusted root.
    rel_escape = {"folders": ["..", "..", "untrusted"], "file": "evil", "extension": ".ghz"}
    abs_inside = {"folders": trusted.split("\\"), "file": "good", "extension": ".ghz"}
    got_escape = check_slot_containment({"relative": rel_escape, "absolute": abs_inside},
                                        {"kind": "file", "directory": doc_dir}, [trusted])
    assert got_escape["contained"] is False
    assert got_escape["reason"] == "outside"
    assert got_escape["forms"]["relative"]["contained"] is False
    assert got_escape["forms"]["absolute"]["contained"] is True

    # Relative form in inner-document / no-path context fails closed.
    for kind in ("inner-document", "no-path"):
        got_inner = check_slot_containment({"relative": rel_inside, "absolute": abs_inside},
                                           {"kind": kind}, [trusted])
        assert got_inner["contained"] is False
        assert got_inner["reason"] == "relative-unmaterializable"

    # Empty slot and empty roots handling.
    empty = check_slot_containment({"relative": None, "absolute": None}, {"kind": "file", "directory": doc_dir}, [trusted])
    assert (empty["contained"], empty["reason"]) == (True, "no-paths")
    no_roots = check_slot_containment({"relative": rel_inside, "absolute": None}, {"kind": "file", "directory": doc_dir}, [])
    assert (no_roots["contained"], no_roots["reason"]) == (False, "no-trusted-roots")

    # Generator `roots` is not consumed on the first form; two distinct roots admit two forms; failure order is deterministic.
    trusted_other = os.path.join(base, "trusted2")
    os.makedirs(trusted_other)
    abs_other = {"folders": trusted_other.split("\\"), "file": "good2", "extension": ".ghz"}
    gen_res = check_slot_containment(
        {"relative": rel_inside, "absolute": abs_other},
        {"kind": "file", "directory": doc_dir},
        (r for r in (trusted, trusted_other)),
    )
    assert gen_res["contained"] is True
    assert gen_res["reason"] == "contained"

    missing_root = os.path.join(base, "no_such_root")
    r_a = check_slot_containment({"relative": rel_escape, "absolute": None}, {"kind": "file", "directory": doc_dir}, [missing_root, trusted])
    r_b = check_slot_containment({"relative": rel_escape, "absolute": None}, {"kind": "file", "directory": doc_dir}, [trusted, missing_root])
    assert r_a["reason"] == "outside" and r_b["reason"] == "outside"
