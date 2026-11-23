"""Both readers, through their command lines only, on every fixture and case of a bundle.

What is asserted, for R1 (C#) and R2 (Python) alike:
  - a development fixture: `inspect` prints exactly the bundle's expected bytes, with exit code 0 for a result and 3
    for a refusal; where it is read, `tree` prints the same bytes from both readers;
  - a negative: exit code 3 and the case's refusal code, from both;
  - a case to be read: `inspect` under the case's limits file prints exactly `expected.json`; `tree` is refused with
    `tree_code` where the case has one, and is otherwise the same bytes from both readers.

Needs `ROOK_GH2_FIXTURES` (the folder of a frozen bundle) and a built R1 command line; without either, the tests that
need them are skipped by name with the reason. `ROOK_GH2_R1` may name another R1 executable. The comparison itself is
tested without any fixture (`test_compare_*`), so that a difference is known to be reported.

A bundle holds no expected tree, so for trees these tests can only require the same non-empty bytes from both readers
— except for the fixtures named in KNOWN_TREES, whose tree form as McNeel's own library reads the file is fixed here
by its SHA-256. Two readers that agree on a wrong tree for such a file fail.

This is the regression form of acceptance. The acceptance run proper also bounds every run in memory, time and output
(`bounded_run.ps1`) and compares every tree with McNeel's reading.
"""
import hashlib
import json
import os
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor

import pytest

HERE = os.path.dirname(os.path.abspath(__file__))
GH2 = os.path.dirname(HERE)
BUNDLE = os.environ.get("ROOK_GH2_FIXTURES", "")
R1_EXE = os.environ.get("ROOK_GH2_R1") or os.path.join(
    GH2, "reader-cs", "Rook.Gh2.Reader.Cli", "bin", "Release", "net8.0", "Rook.Gh2.Reader.Cli.exe")
READERS = {
    "r1": ([R1_EXE], GH2),
    "r2": ([sys.executable, "-E", "-s", "-m", "rook_gh2_reader"], os.path.join(GH2, "reader-py")),
}
SECONDS = 120
# fixture (SHA-256 of the .ghz file, which is its name in a bundle) -> SHA-256 of its canonical tree form, taken from
# McNeel's library's reading of that file (`oracle.exe dump --canonical`), not from either reader.
KNOWN_TREES = {
    "10ab0a6b02435e07da8936023cf94376538cdf99676f50294ed85683a22c4e97": "2d6d7b8e7df4d9ab3c1ef8ecce0ed28a297d1bd7447969ce10605398713665f9",
}


def _why_not():
    if not BUNDLE:
        return "ROOK_GH2_FIXTURES is not set: no bundle to run the readers on"
    if not os.path.isfile(os.path.join(BUNDLE, "index.json")):
        return "ROOK_GH2_FIXTURES has no index.json: %s" % BUNDLE
    if not os.path.isfile(R1_EXE):
        return "the R1 command line is not built: %s" % R1_EXE
    return None


needs_bundle = pytest.mark.skipif(_why_not() is not None, reason=_why_not() or "")


def run(reader, args):
    """(exit code, stdout bytes) of one reader command; a run that does not end is (None, b'')."""
    command, cwd = READERS[reader]
    try:
        p = subprocess.run(command + args, cwd=cwd, capture_output=True, timeout=SECONDS)
    except subprocess.TimeoutExpired:
        return None, b""
    return p.returncode, p.stdout


def refusal_code(out):
    try:
        j = json.loads(out.decode("utf-8"))
    except (UnicodeDecodeError, ValueError):
        return None
    r = j.get("refused") if isinstance(j, dict) else None
    return r.get("code") if isinstance(r, dict) else None


def compare(what, got, want_exit=None, want_bytes=None, want_code=None, same=True):
    """Differences, as text, between the two readers' (exit, stdout) in `got` and what is wanted; [] when none."""
    out = []
    for name in sorted(got):
        code, data = got[name]
        if want_exit is not None and code != want_exit:
            out.append("%s: %s exit %s, wanted %s" % (what, name, code, want_exit))
        if want_bytes is not None and data != want_bytes:
            out.append("%s: %s output differs from the expected bytes" % (what, name))
        if want_code is not None and refusal_code(data) != want_code:
            out.append("%s: %s refusal code %s, wanted %s" % (what, name, refusal_code(data), want_code))
    if same and len(set(d for _, d in got.values())) > 1:
        out.append("%s: the two readers' outputs are not the same bytes" % what)
    return out


def _index():
    with open(os.path.join(BUNDLE, "index.json"), encoding="utf-8") as fh:
        return json.load(fh)


def _path(rel):
    return os.path.join(BUNDLE, *rel.split("/"))


def _read(rel):
    with open(_path(rel), "rb") as fh:
        return fh.read()


def _all(jobs):
    """Run every job (a function returning a list of differences) on a pool; all differences, in job order."""
    with ThreadPoolExecutor(max_workers=max(2, (os.cpu_count() or 4) - 1)) as pool:
        return [d for ds in pool.map(lambda j: j(), jobs) for d in ds]


def _report(diffs):
    assert not diffs, "%d differences; the first: %s" % (len(diffs), " | ".join(diffs[:5]))


TABLE = "contract/examined-types-table.json"


def _both(args):
    return {name: run(name, args) for name in READERS}


@needs_bundle
def test_fixtures_inspect_is_the_expected_bytes_from_both_readers():
    def job(row):
        def go():
            want = _read(row["expected"])
            got = _both(["inspect", _path(row["file"]), "--table", _path(TABLE), "--limits", _path(row["limits"])])
            return compare("inspect " + row["id"], got, want_exit=0 if row["disposition"] == "read" else 3, want_bytes=want)
        return go
    rows = _index()["fixtures"]
    assert rows, "the bundle lists no fixture"
    _report(_all([job(r) for r in rows]))


@needs_bundle
def test_fixtures_tree_is_the_same_bytes_from_both_readers():
    def job(row):
        def go():
            got = _both(["tree", _path(row["file"]), "--limits", _path(row["limits"])])
            diffs = compare("tree " + row["id"], got, want_exit=0)
            if not diffs and not got["r1"][1]:
                diffs.append("tree %s: empty output" % row["id"])
            known = KNOWN_TREES.get(os.path.basename(row["file"])[:-len(".ghz")])
            if known is not None:
                for name in sorted(got):
                    if hashlib.sha256(got[name][1]).hexdigest() != known:
                        diffs.append("tree %s: %s is not the tree McNeel's library reads from this file" % (row["id"], name))
            return diffs
        return go
    rows = [r for r in _index()["fixtures"] if r["disposition"] != "unsupported"]
    assert rows, "the bundle lists no fixture with a tree"
    _report(_all([job(r) for r in rows]))


@needs_bundle
def test_the_bundle_holds_a_fixture_whose_tree_is_fixed_here():
    names = {os.path.basename(r["file"])[:-len(".ghz")] for r in _index()["fixtures"]}
    assert names & set(KNOWN_TREES), "no fixture of KNOWN_TREES is in this bundle: no tree is checked against an outside source"


@needs_bundle
def test_negatives_are_refused_with_their_code_by_both_readers():
    def job(row):
        def go():
            got = _both(["inspect", _path(row["file"]), "--table", _path(TABLE), "--limits", _path(row["limits"])])
            return compare("negative " + row["id"], got, want_exit=3, want_code=row["code"], same=False)
        return go
    rows = _index()["negatives"]
    assert rows, "the bundle lists no negative"
    _report(_all([job(r) for r in rows]))


@needs_bundle
def test_cases_to_be_read_give_the_expected_bytes_and_tree_from_both_readers():
    def job(row):
        def go():
            file, limits = _path(row["file"]), _path(row["limits"])
            diffs = compare("inspect " + row["id"], _both(["inspect", file, "--table", _path(TABLE), "--limits", limits]),
                            want_exit=0, want_bytes=_read(row["expected"]))
            tree = _both(["tree", file, "--limits", limits])
            if row.get("tree_code"):
                diffs += compare("tree " + row["id"], tree, want_exit=3, want_code=row["tree_code"], same=False)
            else:
                diffs += compare("tree " + row["id"], tree, want_exit=0)
                if not tree["r1"][1]:
                    diffs.append("tree %s: empty output" % row["id"])
            return diffs
        return go
    rows = _index()["boundary"]
    assert rows, "the bundle lists no case to be read"
    _report(_all([job(r) for r in rows]))


# ---- the comparison itself, without any fixture: each kind of difference must be reported

GOOD = {"r1": (0, b'{"a":1}'), "r2": (0, b'{"a":1}')}


def test_compare_reports_nothing_for_equal_and_expected_outputs():
    assert compare("x", GOOD, want_exit=0, want_bytes=b'{"a":1}') == []


def test_compare_reports_one_altered_byte_in_one_reader():
    got = dict(GOOD, r2=(0, b'{"a":2}'))
    diffs = compare("x", got, want_exit=0, want_bytes=b'{"a":1}')
    assert any("r2 output differs" in d for d in diffs) and any("not the same bytes" in d for d in diffs)
    assert not any("r1 output differs" in d for d in diffs)


def test_compare_reports_both_readers_agreeing_on_the_wrong_bytes():
    got = {"r1": (0, b'{"a":2}'), "r2": (0, b'{"a":2}')}
    diffs = compare("x", got, want_exit=0, want_bytes=b'{"a":1}')
    assert len(diffs) == 2 and all("differs from the expected bytes" in d for d in diffs)


def test_compare_reports_a_wrong_exit_code_and_a_wrong_refusal_code():
    refused = b'{"refused":{"cause":"c","code":"not_a_zip"}}'
    got = {"r1": (3, refused), "r2": (0, refused)}
    diffs = compare("x", got, want_exit=3, want_code="tree_malformed", same=False)
    assert any("r2 exit 0" in d for d in diffs) and sum("refusal code not_a_zip" in d for d in diffs) == 2


def test_compare_reports_a_run_that_did_not_end():
    assert compare("x", dict(GOOD, r1=(None, b"")), want_exit=0) != []
