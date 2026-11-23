"""No input makes `inspect` or `tree` raise anything but Refusal.

Truncating a zip nearly always ends at the end record, so these tests also damage the bytes
*inside* the archive: every node entry is cut at every length and has its bytes changed one at
a time, and the directory and end record are changed byte by byte.
"""

import io
import json
import zipfile

import pytest

import helpers as h
from helpers import Member
from conftest import cases, default_limits, read_bytes, table
import rook_gh2_reader as reader
from rook_gh2_reader import Refusal, _canon

import test_inspect as ti


def outcome(fn, *args):
    try:
        out = fn(*args)
    except Refusal as r:
        assert isinstance(r.code, str) and isinstance(r.cause, str) and r.cause
        return _canon.dumps({"refused": {"cause": r.cause, "code": r.code}})
    assert isinstance(out, bytes)
    return out


def both(data, tbl, limits):
    a = outcome(reader.inspect, data, tbl, limits)
    b = outcome(reader.tree, data, limits)
    # a complete result or a refusal: either is one canonical JSON value
    for out in (a, b):
        assert out == _canon.dumps(json.loads(out))
    return a, b


def rich_document():
    inner = [h.panel(0, 50), ti.listen(1, [h.int32("DependencyIndex", 1),
                                           h.filepath("Dependency", ti.ABS, ti.REL, index=1)], n=51)]
    blobs = [
        h.panel(0),
        ti.cluster(1, 1, inner),
        ti.cluster(2, 1),
        ti.examined(3, ti.SHOUT, entries=[ti.PIVOT, ("StreamPath", 10, ti.sval("xé"))]),
        h.blob(4, h.obj(ti.OTHER, h.instance(4), [
            h.array("a", h.INT32, [h.i32(i) for i in range(70)]),
            h.array("b", h.BYTE, [b"\x01", b"\x02"]),
            h.array("s", h.STRING, [h.text("a"), h.text("b")]),
            h.item("d", h.DATETIME, bytes(8)), h.item("v", h.VERSION, h.i32(1) * 4),
            h.item("g", h.FLOAT64, bytes(8)), h.filepath("p", None, ti.REL),
        ])),
    ]
    return h.document(blobs, items=[h.boolean("ViewportDragging", False)])


def rebuild(doc, reqs, extra=()):
    return h.ghz(doc, reqs=reqs, extra=list(extra))


def test_every_cut_of_a_node_entry():
    doc = rich_document()
    reqs = h.requirements()
    limits = h.limits()
    whole = both(rebuild(doc, reqs), ti.TABLE, limits)
    assert not whole[0].startswith(b'{"refused"')
    for cut in range(len(doc)):
        a, b = both(rebuild(doc[:cut], reqs), ti.TABLE, limits)
        assert a.startswith(b'{"refused"') and b.startswith(b'{"refused"')
    for cut in range(len(reqs)):
        a, b = both(rebuild(doc, reqs[:cut]), ti.TABLE, limits)
        assert a.startswith(b'{"refused"') and b.startswith(b'{"refused"')


def test_every_byte_of_a_node_entry_changed():
    doc = rich_document()
    reqs = h.requirements()
    limits = h.limits()
    for i in range(len(doc)):
        for value in (0x00, 0xFF, 0x80, (doc[i] + 1) & 0xFF, doc[i] ^ 0x02):
            if value == doc[i]:
                continue
            changed = doc[:i] + bytes([value]) + doc[i + 1:]
            both(rebuild(changed, reqs), ti.TABLE, limits)
    for i in range(len(reqs)):
        for value in (0x00, 0xFF, (reqs[i] + 1) & 0xFF):
            if value == reqs[i]:
                continue
            both(rebuild(doc, reqs[:i] + bytes([value]) + reqs[i + 1:]), ti.TABLE, limits)


def test_bytes_inserted_and_removed_in_a_node_entry():
    doc = rich_document()
    limits = h.limits()
    for i in range(0, len(doc), 3):
        both(rebuild(doc[:i] + doc[i + 1:], None), ti.TABLE, limits)
        both(rebuild(doc[:i] + b"\x00" + doc[i:], None), ti.TABLE, limits)
        both(rebuild(doc[:i] + b"\xff\xff\xff\x7f" + doc[i:], None), ti.TABLE, limits)


def test_every_byte_of_the_container_changed():
    data = rebuild(h.document([h.panel(0)]), h.requirements(), [Member("Plugins.txt", ti.STANDARD_LINE)])
    limits = h.limits()
    for i in range(len(data)):
        for value in (0x00, 0xFF, (data[i] + 1) & 0xFF, data[i] ^ 0x08):
            if value == data[i]:
                continue
            both(data[:i] + bytes([value]) + data[i + 1:], ti.TABLE, limits)


def test_every_cut_of_the_container():
    data = rebuild(rich_document(), h.requirements(), [Member("Plugins.txt", ti.STANDARD_LINE)])
    limits = h.limits()
    for cut in range(len(data)):
        a, b = both(data[:cut], ti.TABLE, limits)
        assert a.startswith(b'{"refused"') and b.startswith(b'{"refused"')
    # and with the end record kept: the directory then points past what is there
    end = data[-22:]
    for cut in range(0, len(data) - 22, 5):
        both(data[:cut] + end, ti.TABLE, limits)


def test_plugins_txt_of_any_bytes():
    limits = h.limits()
    doc = h.document([])
    line = ti.STANDARD_LINE + b"\r\n"
    for i in range(len(line)):
        for value in (0x00, 0x0A, 0x0D, 0x20, 0x22, 0xC3, 0xFF):
            changed = line[:i] + bytes([value]) + line[i + 1:]
            both(rebuild(doc, None, [Member("Plugins.txt", changed)]), ti.TABLE, limits)
        both(rebuild(doc, None, [Member("Plugins.txt", line[:i])]), ti.TABLE, limits)


def test_small_limits_never_raise():
    data = rebuild(rich_document(), h.requirements(), [Member("Plugins.txt", ti.STANDARD_LINE)])
    names = list(h.limits()["limits"])
    for name in names:
        for value in (0, 1, 2, 3, 7, 25, 100):
            both(data, ti.TABLE, h.limits(**{name: value}))
    both(data, ti.TABLE, h.limits(**{name: 0 for name in names}))
    both(data, ti.TABLE, h.limits(**{name: 2 ** 53 - 1 for name in names}))


# --- the same on real files (needs the bundle) ------------------------------------------------

def _members(data):
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        return [(info.filename, z.read(info.filename)) for info in z.infolist()]


def _rezip(members):
    return h.make_zip([Member(name, raw, method=0 if name == "version" else 8) for name, raw in members])


def _sample(kind, every):
    params = cases(kind)
    if len(params) == 1 and params[0].values[0] is None:
        return params
    return params[::every]


@pytest.mark.parametrize("case", _sample("fixtures", 140))
def test_real_node_entries_damaged(case):
    data = read_bytes(*case["file"].split("/"))
    members = _members(data)
    limits = default_limits()
    tbl = table()
    # rebuilt unchanged, the archive gives the same objects as the original
    original = json.loads(outcome(reader.inspect, data, tbl, limits))
    again = json.loads(outcome(reader.inspect, _rezip(members), tbl, limits))
    if "refused" in original:
        assert again == original
    else:
        assert again["objects"] == original["objects"] and again["work"] == original["work"]
    for k, (name, raw) in enumerate(members):
        if not name.endswith(".root") or len(raw) > 8000:
            continue
        for cut in range(0, len(raw), 11):
            changed = members[:k] + [(name, raw[:cut])] + members[k + 1:]
            a, b = both(_rezip(changed), tbl, limits)
            assert a.startswith(b'{"refused"') and b.startswith(b'{"refused"')
        for i in range(0, len(raw), 5):
            for value in (0xFF if i % 2 else (raw[i] + 1) & 0xFF,):
                if value == raw[i]:
                    continue
                changed = members[:k] + [(name, raw[:i] + bytes([value]) + raw[i + 1:])] + members[k + 1:]
                both(_rezip(changed), tbl, limits)
