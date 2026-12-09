"""The zip container, the version entry, expansion and entry names (phases 1 to 6), through `tree`."""

import hashlib
import json
import os
import struct
import zlib

import pytest

import helpers as h
from helpers import Member
import rook_gh2_reader as reader
from rook_gh2_reader import Refusal, _canon

DOC = h.document([h.panel(0)])


def tree(data, **changes):
    return json.loads(reader.tree(data, h.limits(**changes)))


def refused(data, **changes):
    with pytest.raises(Refusal) as info:
        reader.tree(data, h.limits(**changes))
    return info.value


def code(data, **changes):
    return refused(data, **changes).code


def base(*extra, **kw):
    return [Member("version", h.VERSION_ENTRY, method=0), Member("Document.root", DOC)] + list(extra)


# --- a file that is read -----------------------------------------------------------

def test_tree_of_a_small_archive_is_exact():
    notes = b"hello\r\n"
    png = b"\x89PNG"
    doc = h.node("Document", [h.boolean("ViewportDragging", False)], [h.objects([])])
    data = h.make_zip([
        Member("version", h.VERSION_ENTRY, method=0), Member("Document.root", doc),
        Member("Notes.TXT", notes), Member("canvas.png", png, method=0)])
    out = reader.tree(data, h.limits())
    expected = {"entries": [
        {"kind": "other", "name": "version", "length": 25, "sha256": hashlib.sha256(h.VERSION_ENTRY).hexdigest()},
        {"kind": "node", "name": "Document.root", "node": {
            "index": -1, "name": "Document",
            "items": [{"array": False, "index": -1, "name": "ViewportDragging", "type": "Boolean", "value": False}],
            "nodes": [{"index": -1, "name": "Objects", "nodes": [],
                       "items": [{"array": False, "index": -1, "name": "No", "type": "Integer32", "value": 0}]}]}},
        {"kind": "text", "name": "Notes.TXT", "length": len(notes), "sha256": hashlib.sha256(notes).hexdigest()},
        {"kind": "other", "name": "canvas.png", "length": 4, "sha256": hashlib.sha256(png).hexdigest()},
    ]}
    assert out == _canon.dumps(expected)
    assert isinstance(out, bytes)


def test_entries_keep_directory_order_and_both_node_entries_are_read():
    data = h.make_zip([Member("Requirements.root", h.requirements()), Member("Document.root", DOC),
                       Member("version", h.VERSION_ENTRY)])
    t = tree(data)
    assert [e["name"] for e in t["entries"]] == ["Requirements.root", "Document.root", "version"]
    assert [e["kind"] for e in t["entries"]] == ["node", "node", "other"]
    assert t["entries"][0]["node"]["name"] == "Requirements"


def test_the_source_may_be_a_path_and_the_output_does_not_depend_on_it(tmp_path):
    data = h.make_zip(base())
    expected = reader.tree(data, h.limits())
    a = tmp_path / "a.ghz"
    b = tmp_path / "sub" / "another name.bin"
    b.parent.mkdir()
    a.write_bytes(data)
    b.write_bytes(data)
    assert reader.tree(a, h.limits()) == expected
    assert reader.tree(str(b), h.limits()) == expected
    assert reader.tree(bytearray(data), h.limits()) == expected
    assert reader.tree(memoryview(data), h.limits()) == expected


def test_a_source_that_cannot_be_opened_is_an_os_error(tmp_path):
    with pytest.raises(OSError):
        reader.tree(tmp_path / "missing.ghz", h.limits())
    with pytest.raises(OSError):
        reader.tree(tmp_path, h.limits())
    with pytest.raises(OSError):
        reader.inspect(tmp_path / "missing.ghz", h.EMPTY_TABLE, h.limits())


def test_limits_and_table_are_validated_before_the_file_is_looked_at(tmp_path):
    with pytest.raises(ValueError):
        reader.tree(b"", {"revision": "x", "limits": {}})
    with pytest.raises(ValueError):
        reader.inspect(b"", {"revision": "x"}, h.limits())
    with pytest.raises(ValueError):
        reader.inspect(tmp_path / "missing.ghz", h.EMPTY_TABLE, {})


# --- phase 1 -----------------------------------------------------------------------

def test_size():
    data = h.make_zip(base())
    assert tree(data, archive_bytes=len(data))["entries"]
    r = refused(data, archive_bytes=len(data) - 1)
    assert (r.code, r.cause) == ("archive_too_large", "the file is larger than %d bytes" % (len(data) - 1))
    # the size comes before the end record
    assert code(b"x" * 100, archive_bytes=99) == "archive_too_large"


def test_size_of_a_file_on_disk(tmp_path):
    data = h.make_zip(base())
    p = tmp_path / "f.ghz"
    p.write_bytes(data)
    with pytest.raises(Refusal) as info:
        reader.tree(p, h.limits(archive_bytes=len(data) - 1))
    assert info.value.code == "archive_too_large"


def test_no_more_than_the_limit_and_one_byte_is_taken_from_a_file(tmp_path):
    from rook_gh2_reader import _archive
    p = tmp_path / "long.bin"
    p.write_bytes(b"x" * 5000)
    src = _archive.Source(p, 100)
    assert src.size == 101
    src.close()
    src = _archive.Source(p, 10 ** 15)
    assert src.size == 5000 and src.read(4990, 100) == b"x" * 10
    src.close()
    for given in (b"x" * 5000, bytearray(b"x" * 5000), memoryview(b"x" * 5000)):
        assert _archive.Source(given, 100).size > 100
    empty = tmp_path / "empty.bin"
    empty.write_bytes(b"")
    assert _archive.Source(empty, 100).size == 0


# --- one reading (cli.md) ------------------------------------------------------------

def _after_the_archive_is_read(monkeypatch, action):
    """Run `action` once the container has been read and before the node trees are."""
    from rook_gh2_reader import _api
    real = _api._read_trees

    def hooked(*args):
        action()
        return real(*args)
    monkeypatch.setattr(_api, "_read_trees", hooked)


def test_a_result_describes_one_reading_of_the_file(tmp_path, monkeypatch):
    # longer than any buffer a file object keeps, so that a second look would see the change
    data = h.make_zip(base(Member("Notes.txt", b"n"), Member("blob.bin", os.urandom(300_000), method=0)))
    expected = reader.inspect(data, h.EMPTY_TABLE, h.limits())
    assert json.loads(expected)["archive"]["sha256"] == hashlib.sha256(data).hexdigest()
    p = tmp_path / "f.ghz"
    p.write_bytes(data)
    changed = bytearray(data)
    changed[len(data) // 2] ^= 0xFF                       # the same length, other bytes
    _after_the_archive_is_read(monkeypatch, lambda: p.write_bytes(bytes(changed)))
    # the hash is of the bytes that were parsed, not of what the file holds afterwards
    assert reader.inspect(p, h.EMPTY_TABLE, h.limits()) == expected
    assert p.read_bytes() == bytes(changed)


def test_the_file_is_not_gone_back_to(tmp_path, monkeypatch):
    data = h.make_zip(base(Member("Notes.txt", b"n")))
    expected = reader.inspect(data, h.EMPTY_TABLE, h.limits())
    expected_tree = reader.tree(data, h.limits())
    p = tmp_path / "f.ghz"
    p.write_bytes(data)
    # by then the file is closed (on Windows it could not be removed otherwise) and is not needed again
    _after_the_archive_is_read(monkeypatch, lambda: os.remove(p))
    assert reader.inspect(p, h.EMPTY_TABLE, h.limits()) == expected
    assert not p.exists()
    p.write_bytes(data)
    assert reader.tree(p, h.limits()) == expected_tree
    assert not p.exists()


def test_a_file_that_grows_or_shrinks_is_read_as_what_was_taken(tmp_path):
    """The size the file reports is only a hint for the one pass over its bytes."""
    from rook_gh2_reader import _archive
    data = h.make_zip(base())
    p = tmp_path / "f.ghz"
    p.write_bytes(data + b"tail")
    with open(p, "rb", buffering=0) as f:
        assert bytes(_archive._take(f, 10 ** 9, hint=len(data))) == data + b"tail"      # it grew
    with open(p, "rb", buffering=0) as f:
        assert bytes(_archive._take(f, 10 ** 9, hint=10 ** 6)) == data + b"tail"        # it shrank
    with open(p, "rb", buffering=0) as f:
        assert bytes(_archive._take(f, len(data), hint=0)) == data


# --- phase 2 -----------------------------------------------------------------------

@pytest.mark.parametrize("data", [
    b"", b"PK", b"x" * 21, b"x" * 22, b"plain text, long enough to hold an end record " * 3,
    h.make_zip(base(), comment=b"abc"),
    h.make_zip(base(), comment_length=3),
    h.make_zip(base(), gap=b"\x00\x00\x00\x00"),
    h.make_zip(base(), signature=b"PK\x05\x07"),
    h.make_zip(base(), dir_offset=0),
    h.make_zip(base(), dir_size=0),
    h.make_zip(base(), entries_total=3, entries_disk=3),
    h.make_zip(base(), entries_total=1, entries_disk=1),
])
def test_not_a_zip(data):
    r = refused(data)
    assert (r.code, r.cause) == ("not_a_zip", "no zip end record was found")


def test_directory_must_be_filled_exactly():
    # four bytes that belong to the directory by its recorded size but to no record
    data = h.make_zip(base(), gap=b"\x00\x00\x00\x00")
    size = struct.unpack_from("<I", data, len(data) - 10)[0]
    patched = data[:len(data) - 10] + struct.pack("<I", size + 4) + data[len(data) - 6:]
    assert code(patched) == "not_a_zip"
    # a record whose signature is wrong
    data = bytearray(h.make_zip(base()))
    offset = struct.unpack_from("<I", data, len(data) - 6)[0]
    data[offset + 3] = 9
    assert code(bytes(data)) == "not_a_zip"


def test_empty_archive_has_no_version_entry():
    assert code(h.make_zip([])) == "version_entry_missing"


def test_directory_size_limit():
    data = h.make_zip(base())
    size = struct.unpack_from("<I", data, len(data) - 10)[0]
    assert tree(data, directory_bytes=size)
    r = refused(data, directory_bytes=size - 1)
    assert r.code == "zip_directory_too_large"
    assert r.cause == "the zip directory is %d bytes; the limit is %d" % (size, size - 1)
    # the end record is judged first
    assert code(h.make_zip(base(), comment=b"abc"), directory_bytes=0) == "not_a_zip"


def test_entry_count_limits():
    data = h.make_zip(base())
    assert tree(data, declared_entries=2, actual_entries=2)
    r = refused(data, declared_entries=1)
    assert (r.code, r.cause) == ("too_many_entries", "the zip declares 2 entries; the limit is 1")
    r = refused(data, actual_entries=1)
    assert (r.code, r.cause) == ("too_many_entries", "the zip declares 2 entries; the limit is 1")
    assert refused(data, declared_entries=1, actual_entries=0).cause == "the zip declares 2 entries; the limit is 1"
    # the directory's size is judged before the count, and the count before the disk numbers
    assert code(data, declared_entries=1, directory_bytes=0) == "zip_directory_too_large"
    assert code(h.make_zip(base(), disk=1), declared_entries=1) == "too_many_entries"


def test_end_record_features():
    for knobs in ({"disk": 1}, {"dir_disk": 1}, {"entries_disk": 1}):
        r = refused(h.make_zip(base(), **knobs))
        assert r.code == "zip_unsupported_feature"
        assert r.cause == "entry -1 uses a zip feature Grasshopper 2 files do not use: multiple disks"
    # twenty bytes before the end record that begin with the zip64 locator's signature
    locator = b"PK\x06\x07" + b"\x00" * 16
    data = h.make_zip(base()[:1] + [Member("Document.root", DOC, entry_comment=locator)])
    r = refused(data)
    assert r.cause == "entry -1 uses a zip feature Grasshopper 2 files do not use: zip64"
    # (the same twenty bytes without that signature are only an entry comment)
    r = refused(h.make_zip(base()[:1] + [Member("Document.root", DOC, entry_comment=b"x" * 20)]))
    assert r.cause == "entry 1 uses a zip feature Grasshopper 2 files do not use: entry comment"


# --- phase 3 -----------------------------------------------------------------------

@pytest.mark.parametrize("knobs,feature", [
    ({"flags": 1}, "encryption"),
    ({"flags": 9}, "encryption"),
    ({"flags": 8}, "data descriptor"),
    ({"flags": 0x808}, "data descriptor"),
    ({"flags": 0x800}, "flags"),
    ({"flags": 0x10}, "flags"),
    ({"flags": 0x800, "version_needed": 45}, "flags"),
    ({"version_needed": 45}, "version needed"),
    ({"version_needed": 21}, "version needed"),
    ({"version_needed": 45, "extra": b"\x01\x00\x00\x00"}, "version needed"),
    ({"extra": b"\x01\x00\x00\x00"}, "extra field"),
    ({"extra": b"\x01\x00\x00\x00", "entry_comment": b"hi"}, "extra field"),
    ({"entry_comment": b"hi"}, "entry comment"),
    ({"entry_comment": b"hi", "disk_start": 1}, "entry comment"),
    ({"disk_start": 1}, "multiple disks"),
])
def test_record_features_in_their_order(knobs, feature):
    data = h.make_zip(base(Member("Notes.txt", b"n", **knobs)))
    r = refused(data)
    assert r.code == "zip_unsupported_feature"
    assert r.cause == "entry 2 uses a zip feature Grasshopper 2 files do not use: " + feature


def test_compression_method():
    data = h.make_zip(base(Member("Notes.txt", b"n", method=12, payload=b"n")))
    assert refused(data).cause.endswith("entry 2 uses a zip feature Grasshopper 2 files do not use: compression method")
    data = h.make_zip(base(Member("Notes.txt", b"n", method=12, payload=b"n", version_needed=46)))
    assert refused(data).cause.endswith(": compression method")
    data = h.make_zip(base(Member("Notes.txt", b"n", method=12, payload=b"n", flags=0x800)))
    assert refused(data).cause.endswith(": flags")


def test_flag_bits_one_and_two_and_a_high_version_byte_are_allowed():
    data = h.make_zip(base(Member("a.txt", b"n", flags=2), Member("b.txt", b"n", flags=6),
                           Member("c.txt", b"n", version_needed=0x0314)))
    assert len(tree(data)["entries"]) == 5


@pytest.mark.parametrize("name", [
    b"", b"caf\xe9.txt", b"a\x1fb", b"a\x7fb", b"/abs.txt", b"\\abs.txt", b"C:x", b"a:", b"a/../b.txt",
    b"..", b"..\\b.txt", b"a\\..", b"a/..", b"../x", b"a\x00b",
])
def test_unsafe_names(name):
    r = refused(h.make_zip(base(Member(name, b"n"))))
    assert (r.code, r.cause) == ("entry_name_unsafe", "entry 2 has a name that is absolute or leaves the archive")


@pytest.mark.parametrize("name", [b"a..b", b"...", b"a/.../b", b".", b"a b", b"ab:c", b"~!@#$%^&()[]{}';,=+-_`"])
def test_names_that_are_not_unsafe(name):
    assert tree(h.make_zip(base(Member(name, b"n"))))["entries"][2]["name"] == name.decode("ascii")


def test_duplicate_names():
    for a, b in ((b"Notes.txt", b"notes.TXT"), (b"a\\b.txt", b"a/b.txt"), (b"x", b"x")):
        r = refused(h.make_zip(base(Member(a, b"1"), Member(b, b"2"))))
        assert (r.code, r.cause) == ("entry_name_duplicate", "entries 2 and 3 have the same name")
    r = refused(h.make_zip(base(Member("document.ROOT", DOC))))
    assert r.cause == "entries 1 and 2 have the same name"


def test_records_are_judged_one_after_another():
    # a feature is judged before the name of the same record ...
    data = h.make_zip(base(Member("../x.txt", b"n", method=12, payload=b"n")))
    assert code(data) == "zip_unsupported_feature"
    # ... but an earlier record's name before a later record's feature
    data = h.make_zip(base(Member("../x.txt", b"n"), Member("y.txt", b"n", flags=1)))
    assert code(data) == "entry_name_unsafe"
    data = h.make_zip(base(Member("x.txt", b"n"), Member("X.TXT", b"n"), Member("/y", b"n")))
    assert code(data) == "entry_name_duplicate"
    # the whole directory is judged before the version entry and before any expansion
    data = h.make_zip([Member("Document.root", DOC, crc=1), Member("a", b""), Member("A", b"")])
    assert code(data) == "entry_name_duplicate"


# --- phase 4 -----------------------------------------------------------------------

def test_version_entry_missing():
    r = refused(h.make_zip([Member("Document.root", DOC)]))
    assert (r.code, r.cause) == ("version_entry_missing", "the archive has no entry named version")
    assert code(h.make_zip([Member("Version", h.VERSION_ENTRY), Member("Document.root", DOC)])) == "version_entry_missing"
    # before any expansion failure
    assert code(h.make_zip([Member("Document.root", DOC, crc=1)])) == "version_entry_missing"


def test_version_entry_malformed():
    for size in (24, 26, 0):
        r = refused(h.make_zip([Member("version", h.VERSION_ENTRY[:size] if size < 25 else h.VERSION_ENTRY + b"\x00"),
                                Member("Document.root", DOC)]))
        assert (r.code, r.cause) == ("version_entry_malformed", "the version entry is %d bytes; 25 were expected" % size)
    for knobs in ({"crc": 7}, {"local_name": b"versioN"}, {"local_crc": 7}, {"local_extra": b"abcd"},
                  {"offset": 1}, {"local_usize": 24}, {"local_flags": 2}, {"local_method": 8},
                  {"csize": 24}, {"usize": 25, "payload": h.VERSION_ENTRY[:24]}):
        r = refused(h.make_zip([Member("version", h.VERSION_ENTRY, method=0, **knobs), Member("Document.root", DOC)]))
        assert (r.code, r.cause) == ("version_entry_malformed", "the version entry is 25 bytes; 25 were expected"), knobs
    # the version entry is expanded alone, before any other entry
    data = h.make_zip([Member("Document.root", DOC, crc=1), Member("version", h.VERSION_ENTRY[:24])])
    assert code(data) == "version_entry_malformed"
    # a deflated version entry is not refused: stored is what files show, not a rule
    data = h.make_zip([Member("version", h.VERSION_ENTRY, method=8), Member("Document.root", DOC)])
    assert tree(data)["entries"][0]["length"] == 25


def test_format_version():
    for v in (1, 3, 0, -1):
        r = refused(h.make_zip([Member("version", h.i32(v) + bytes(21)), Member("Document.root", DOC)]))
        assert (r.code, r.cause) == ("format_version_unsupported", "format version %d is not supported" % v)
    data = h.make_zip([Member("version", h.i32(1) + bytes(21)), Member("Document.root", DOC, crc=1)])
    assert code(data) == "format_version_unsupported"


# --- phase 5 -----------------------------------------------------------------------

def test_entry_and_total_size_limits():
    assert len(DOC) < 999
    data = h.make_zip(base(Member("Notes.txt", b"n" * 1000)))
    total = 25 + len(DOC) + 1000
    assert tree(data, entry_uncompressed_bytes=1000, total_uncompressed_bytes=total)
    r = refused(data, entry_uncompressed_bytes=999)
    assert (r.code, r.cause) == ("entry_too_large", "entry 2 expands past 999 bytes")
    r = refused(data, total_uncompressed_bytes=total - 1)
    assert (r.code, r.cause) == ("archive_expands_too_much", "the entries expand past %d bytes in total" % (total - 1))
    # for one entry, its own size is judged before the running total ...
    assert code(data, entry_uncompressed_bytes=999, total_uncompressed_bytes=total - 1) == "entry_too_large"
    # ... but an earlier entry's total before a later entry's own size
    assert code(data, entry_uncompressed_bytes=999, total_uncompressed_bytes=10) == "archive_expands_too_much"


def test_a_recorded_size_is_refused_without_expanding():
    bomb = Member("big.bin", b"", usize=1 << 30, payload=b"\x00" * 16, csize=16)
    r = refused(h.make_zip(base(bomb)))
    assert (r.code, r.cause) == ("entry_too_large", "entry 2 expands past 67108864 bytes")


def test_an_entry_that_expands_past_its_recorded_size_is_stopped():
    real = b"\x00" * (32 << 20)
    bomb = Member("big.bin", real, usize=10)
    r = refused(h.make_zip(base(bomb)))
    assert (r.code, r.cause) == ("zip_integrity_failure", "entry 2 does not match its recorded size or checksum")


@pytest.mark.parametrize("knobs", [
    {"crc": 1},
    {"usize": 101},
    {"usize": 99},
    {"local_name": b"Notes.txT"},
    {"local_name": b"Notes.txt2"},
    {"local_flags": 2},
    {"local_method": 0},
    {"local_crc": 5},
    {"local_usize": 99},
    {"local_csize": 1},
    {"local_extra": b"\x00\x00\x00\x00"},
    {"offset": 3},
    {"offset": 10 ** 9},
    {"payload": b"\xff\xff\xff\xff\xff"},
    {"payload": b""},
])
def test_integrity(knobs):
    data = h.make_zip(base(Member("Notes.txt", b"n" * 100, **knobs)))
    r = refused(data)
    assert (r.code, r.cause) == ("zip_integrity_failure", "entry 2 does not match its recorded size or checksum")


def test_compressed_size_must_be_used_exactly():
    good = h._deflate(b"n" * 100)
    for payload in (good + b"\x00", good[:-1], good + good):
        data = h.make_zip(base(Member("Notes.txt", b"n" * 100, payload=payload)))
        assert code(data) == "zip_integrity_failure"
    # a stored entry has equal sizes
    data = h.make_zip(base(Member("Notes.txt", b"n" * 100, method=0, payload=b"n" * 101)))
    assert code(data) == "zip_integrity_failure"
    # a byte of slack after an entry's data is not part of it (contiguous entries are not a rule)
    data = h.make_zip(base(Member("Notes.txt", b"n" * 100, method=0, payload=b"n" * 101, csize=100)))
    assert tree(data)["entries"][2]["length"] == 100


def test_data_must_end_before_the_directory():
    # the last entry claims one byte more than lies before the directory; that byte is the
    # directory's first (P), and the recorded checksum is right for the 101 bytes
    data = h.make_zip(base(Member("Notes.txt", b"n" * 100, method=0, csize=101, usize=101,
                                  crc=zlib.crc32(b"n" * 100 + b"P"))))
    assert code(data) == "zip_integrity_failure"


def test_empty_entries():
    data = h.make_zip(base(Member("empty.txt", b"", method=0), Member("e2.txt", b"", method=8)))
    t = tree(data)
    assert t["entries"][2] == {"kind": "text", "name": "empty.txt", "length": 0,
                               "sha256": hashlib.sha256(b"").hexdigest()}
    assert t["entries"][3]["length"] == 0


def test_expansion_goes_in_directory_order():
    bad = Member("a.txt", b"n" * 100, crc=1)
    big = Member("b.txt", b"n" * 1000)
    assert code(h.make_zip(base(bad, big)), entry_uncompressed_bytes=999) == "zip_integrity_failure"
    assert code(h.make_zip(base(big, bad)), entry_uncompressed_bytes=999) == "entry_too_large"


def test_a_large_entry_is_read_whole():
    payload = os.urandom(1 << 16) * 40          # 2.6 MB, compressible only across the repeats
    data = h.make_zip(base(Member("blob.bin", payload), Member("stored.bin", payload, method=0)))
    t = tree(data)
    digest = hashlib.sha256(payload).hexdigest()
    assert t["entries"][2] == {"kind": "other", "name": "blob.bin", "length": len(payload), "sha256": digest}
    assert t["entries"][3]["sha256"] == digest


# --- phase 6 -----------------------------------------------------------------------

def test_unlisted_node_entries():
    for name in ("Other.root", "x.ROOT", ".root", "dir/Document.root", "Requirements.rooT"):
        r = refused(h.make_zip(base(Member(name, h.node("x")))))
        assert (r.code, r.cause) == (
            "node_entry_unlisted", "the archive holds a node entry that is not a known one: entry 2"), name
    # the first such record is named
    data = h.make_zip([Member("a.root", b""), Member("version", h.VERSION_ENTRY), Member("b.root", b"")])
    assert refused(data).cause.endswith("entry 0")


def test_an_entry_whose_name_ends_in_data_is_refused():
    """Description revision 3, section 1: the suffix is reserved, whatever the entry holds."""
    cause = "the archive holds a node entry that is not a known one: entry 2"
    for name, content in (("x.data", b""), ("EXTRA.DATA", h.node("x")), ("a/b.Data", b"anything"),
                          (".data", b""), ("Document.root.dAtA", DOC)):
        data = h.make_zip(base(Member(name, content)))
        r = refused(data)
        assert (r.code, r.cause) == ("node_entry_unlisted", cause), name
        with pytest.raises(Refusal) as info:
            reader.inspect(data, h.EMPTY_TABLE, h.limits())
        assert (info.value.code, info.value.cause) == ("node_entry_unlisted", cause), name
    # only the suffix counts
    for name in ("data", "xdata", "x.dat", "x.data.bak", "x.datax", "x.data ", "x.data/y"):
        assert tree(h.make_zip(base(Member(name, b"n"))))["entries"][2]["kind"] == "other", name
    assert tree(h.make_zip(base(Member("x.data.txt", b"n"))))["entries"][2]["kind"] == "text"
    # the first such record is named, a `.root` one or a `.data` one
    data = h.make_zip([Member("a.data", b""), Member("version", h.VERSION_ENTRY), Member("b.root", b"")])
    assert refused(data).cause.endswith("entry 0")
    data = h.make_zip([Member("version", h.VERSION_ENTRY), Member("b.root", b""), Member("a.data", b"")])
    assert refused(data).cause.endswith("entry 1")
    # before the missing Document.root, after expansion, before the node trees
    assert code(h.make_zip([Member("version", h.VERSION_ENTRY), Member("x.data", b"")])) == "node_entry_unlisted"
    assert code(h.make_zip(base(Member("x.data", b"n", crc=1)))) == "zip_integrity_failure"
    assert code(h.make_zip(base(Member("x.data", bytes(1000)))), entry_uncompressed_bytes=999) == "entry_too_large"
    broken = h.make_zip([Member("version", h.VERSION_ENTRY), Member("Document.root", b"\x01"), Member("x.data", b"")])
    assert code(broken) == "node_entry_unlisted"


def test_document_entry_missing():
    data = h.make_zip([Member("version", h.VERSION_ENTRY), Member("Requirements.root", h.requirements())])
    r = refused(data)
    assert (r.code, r.cause) == ("document_entry_missing", "the archive has no Document.root entry")
    # an unlisted node entry is named first
    data = h.make_zip([Member("version", h.VERSION_ENTRY), Member("document.root", DOC)])
    assert code(data) == "node_entry_unlisted"


def test_phase_order_around_entry_names():
    # expansion (5) before entry names (6)
    data = h.make_zip(base(Member("Other.root", h.node("x")), Member("Notes.txt", b"n", crc=1)))
    assert code(data) == "zip_integrity_failure"
    # entry names (6) before node trees (7)
    data = h.make_zip([Member("version", h.VERSION_ENTRY), Member("Document.root", b"\x01"),
                       Member("Other.root", h.node("x"))])
    assert code(data) == "node_entry_unlisted"
    # a tree failure in the first node entry before one in the second
    data = h.make_zip([Member("version", h.VERSION_ENTRY), Member("Requirements.root", b"\x02"),
                       Member("Document.root", b"\x01")])
    assert code(data) == "tree_truncated"
    # an expansion failure in a late entry before a tree failure in an early one
    data = h.make_zip([Member("version", h.VERSION_ENTRY), Member("Document.root", b"\x01"),
                       Member("Notes.txt", b"n", crc=1)])
    assert code(data) == "zip_integrity_failure"


def test_the_output_of_tree_is_bounded_by_result_bytes():
    data = h.make_zip(base(Member("Notes.txt", b"n")))
    out = reader.tree(data, h.limits())
    assert reader.tree(data, h.limits(result_bytes=len(out))) == out
    r = refused(data, result_bytes=len(out) - 1)
    assert (r.code, r.cause) == (
        "work_limit_exceeded", "the file exceeds the limit result_bytes of %d" % (len(out) - 1))
    assert code(data, result_bytes=0) == "work_limit_exceeded"
    # it is the one check after the node trees: any earlier failure comes first
    assert code(h.make_zip(base(Member("Notes.txt", b"n", crc=1))), result_bytes=0) == "zip_integrity_failure"
    broken = h.make_zip([Member("version", h.VERSION_ENTRY), Member("Document.root", h.node("r") + b"\x00")])
    assert code(broken, result_bytes=0) == "tree_trailing_bytes"
    # the other work limits are not `tree`'s
    assert reader.tree(data, h.limits(total_work=0, expanded_documents=0, expanded_objects=0, expanded_bytes=0)) == out


def test_a_long_tree_is_refused_without_being_built():
    # 300,000 nodes: a tree of some fifteen megabytes; under a small limit almost none of it is produced
    leaves = b"".join(b"\x02\x01n" + h.i32(k) + b"\x00" + bytes(8) for k in range(300000))
    doc = h.node("Document", [], [h.objects([]), h.node("Zs", [], [leaves], n_children=300000)])
    data = h.ghz(doc)
    import time
    start = time.perf_counter()
    assert code(data, result_bytes=1000) == "work_limit_exceeded"
    quick = time.perf_counter() - start
    start = time.perf_counter()
    whole = reader.tree(data, h.limits())
    slow = time.perf_counter() - start
    assert len(whole) > 10_000_000
    assert quick < slow       # the refusal did not wait for the whole output
    assert code(data, result_bytes=len(whole) - 1) == "work_limit_exceeded"
    assert reader.tree(data, h.limits(result_bytes=len(whole))) == whole


def test_tree_does_not_judge_objects_or_manifests():
    doc = h.node("NotADocument")
    reqs = h.node("NotRequirements")
    data = h.make_zip([Member("version", h.VERSION_ENTRY), Member("Document.root", doc),
                       Member("Requirements.root", reqs), Member("Plugins.txt", b"\xff not a manifest")])
    assert [e["kind"] for e in tree(data)["entries"]] == ["other", "node", "node", "text"]
    assert code(data, total_nodes=1) == "tree_too_many_nodes"     # totals run across both node entries
    assert tree(data, total_nodes=2, total_work=0, expanded_bytes=0)
