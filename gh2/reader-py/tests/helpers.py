"""Builders the tests use to make node trees and zip archives of their own.

Nothing here is used by the reader. The zip writer is deliberately dumb and
has a knob for every field the archive rules look at.
"""

import struct
import zlib

BOOLEAN, BYTE, INT32, DATETIME, GUID, FLOAT32, FLOAT64 = 1, 2, 4, 64, 128, 512, 1024
DECIMAL, COMPLEX, VERSION, STRING, FILEPATH = 2048, 4096, 8192, 16384, 65536


def i32(n):
    return struct.pack("<i", n)


def length(n):
    out = bytearray()
    while True:
        b = n & 0x7F
        n >>= 7
        if n:
            out.append(b | 0x80)
        else:
            out.append(b)
            return bytes(out)


def text(s):
    raw = s.encode("utf-8") if isinstance(s, str) else bytes(s)
    return length(len(raw)) + raw


def guid(textform):
    h = textform.replace("-", "")
    b = bytes.fromhex(h)
    return b[3::-1] + b[5:3:-1] + b[7:5:-1] + b[8:]


def item(name, code, value, index=-1):
    return text(name) + i32(index) + i32(code) + value


def boolean(name, v, index=-1):
    return item(name, BOOLEAN, b"\x01" if v else b"\x00", index)


def int32(name, v, index=-1):
    return item(name, INT32, i32(v), index)


def string(name, v, index=-1):
    return item(name, STRING, text(v), index)


def guid_item(name, v, index=-1):
    return item(name, GUID, guid(v), index)


def array(name, code, elements, index=-1, count=None):
    body = b"".join(elements)
    return item(name, -code, i32(len(elements) if count is None else count) + body, index)


def form(folders, file, extension):
    return i32(len(folders)) + b"".join(text(f) for f in folders) + text(file) + text(extension)


def filepath(name, absolute=None, relative=None, index=-1):
    v = b""
    v += b"\x01" + form(*absolute) if absolute else b"\x00"
    v += b"\x01" + form(*relative) if relative else b"\x00"
    return item(name, FILEPATH, v, index)


def node(name, items=(), children=(), index=-1, marker=2, flag=0, n_items=None, n_children=None):
    return (
        bytes([marker]) + text(name) + i32(index) + bytes([flag])
        + i32(len(items) if n_items is None else n_items)
        + i32(len(children) if n_children is None else n_children)
        + b"".join(items) + b"".join(children)
    )


# --- GH2 shapes -------------------------------------------------------------

PANEL = "00000000-1b2e-45d0-b808-a7806c466338"
CLUSTER = "00000000-5b8c-4ffa-b0d9-38e86ca1f51d"


def obj(type_id, instance_id, items=(), children=()):
    all_items = list(items) + [guid_item("__ioid", type_id), guid_item("id", instance_id)]
    all_items.sort(key=_item_key)
    kids = sorted(children, key=_node_key)
    return node("obj", all_items, kids)


def blob(index, obj_node, items=()):
    return node("blob", list(items), [obj_node], index=index)


def objects(blobs, no=None):
    return node("Objects", [int32("No", len(blobs) if no is None else no)], blobs)


def document(blobs=(), name="Document", items=(), extra_children=(), index=-1):
    kids = sorted(list(extra_children) + [objects(list(blobs))], key=_node_key)
    return node(name, sorted(items, key=_item_key), kids, index=index)


def instance(n):
    return "00000000-0000-4000-8000-%012x" % n


def panel(index, n=None):
    return blob(index, obj(PANEL, instance(index if n is None else n)))


def _read_len(raw, pos):
    result = shift = 0
    while True:
        b = raw[pos]
        pos += 1
        result |= (b & 0x7F) << shift
        shift += 7
        if b < 0x80:
            return result, pos


def _item_key(raw):
    n, pos = _read_len(raw, 0)
    return raw[pos:pos + n], struct.unpack_from("<i", raw, pos + n)[0]


def _node_key(raw):
    n, pos = _read_len(raw, 1)
    return raw[pos:pos + n], struct.unpack_from("<i", raw, pos + n)[0]


VERSION_ENTRY = i32(2) + bytes(range(21))


def requirements(plugins=(("00000000-390c-4df5-8778-eca7227dc7cb", "Grasshopper", [PANEL]),)):
    kids = []
    for i, (pid, name, objs) in enumerate(plugins):
        kids.append(node("plugin", [
            boolean("core", True),
            guid_item("id", pid),
            string("name", name),
            array("objects", GUID, [guid(o) for o in objs]),
            item("version", VERSION, i32(9) + i32(1) + i32(26315) + i32(13001)),
        ], index=i))
    return node("Requirements", [int32("count", len(kids))], kids)


# --- a zip writer with knobs ---------------------------------------------------


class Member:
    def __init__(self, name, data, method=8, **knobs):
        self.name = name.encode("ascii") if isinstance(name, str) else name
        self.data = data
        self.method = method
        self.knobs = knobs


def _deflate(data):
    c = zlib.compressobj(6, zlib.DEFLATED, -15)
    return c.compress(data) + c.flush()


def make_zip(members, comment=b"", gap=b"", prefix=b"", **end):
    """Build an archive. ``members`` are Member objects or (name, data) pairs.

    Member knobs: flags, version_needed, extra (directory), local_extra, entry_comment,
    disk_start, crc, usize, csize, local_name, local_flags, local_method, local_crc,
    local_usize, local_csize, payload (raw stored bytes instead of compressing ``data``),
    offset (the directory's local-header offset).
    End knobs: disk, dir_disk, entries_disk, entries_total, dir_size, dir_offset,
    comment_length, signature.
    """
    out = bytearray(prefix)
    records = []
    for m in members:
        if not isinstance(m, Member):
            m = Member(*m)
        k = m.knobs
        payload = k.get("payload")
        if payload is None:
            payload = m.data if m.method == 0 else _deflate(m.data)
        crc = k.get("crc", zlib.crc32(m.data) & 0xFFFFFFFF)
        usize = k.get("usize", len(m.data))
        csize = k.get("csize", len(payload))
        flags = k.get("flags", 0)
        needed = k.get("version_needed", 20)
        local_name = k.get("local_name", m.name)
        local_extra = k.get("local_extra", b"")
        offset = len(out)
        out += struct.pack(
            "<4sHHHHHIIIHH", b"PK\x03\x04", needed, k.get("local_flags", flags),
            k.get("local_method", m.method), 0, 0x21, k.get("local_crc", crc),
            k.get("local_csize", csize), k.get("local_usize", usize),
            len(local_name), len(local_extra))
        out += local_name + local_extra + payload
        extra = k.get("extra", b"")
        ecomment = k.get("entry_comment", b"")
        records.append(struct.pack(
            "<4sHHHHHHIIIHHHHHII", b"PK\x01\x02", 20, needed, flags, m.method, 0, 0x21,
            crc, csize, usize, len(m.name), len(extra), len(ecomment),
            k.get("disk_start", 0), 0, 0, k.get("offset", offset)) + m.name + extra + ecomment)
    dir_offset = len(out)
    directory = b"".join(records)
    out += directory + gap
    out += struct.pack(
        "<4sHHHHIIH", end.get("signature", b"PK\x05\x06"), end.get("disk", 0),
        end.get("dir_disk", 0), end.get("entries_disk", len(records)),
        end.get("entries_total", len(records)), end.get("dir_size", len(directory)),
        end.get("dir_offset", dir_offset), end.get("comment_length", len(comment)))
    out += comment
    return bytes(out)


def ghz(document_root=None, extra=(), version=VERSION_ENTRY, reqs=None, first=()):
    """A well-formed archive: version, Document.root, optionally Requirements.root, then extras."""
    members = list(first)
    if version is not None:
        members.append(Member("version", version, method=0))
    if document_root is None:
        document_root = document([])
    members.append(Member("Document.root", document_root))
    if reqs is not None:
        members.append(Member("Requirements.root", reqs))
    members.extend(extra)
    return make_zip(members)


def limits(**changes):
    values = {
        "archive_bytes": 67108864, "declared_entries": 64, "actual_entries": 64,
        "directory_bytes": 65536, "entry_uncompressed_bytes": 67108864,
        "total_uncompressed_bytes": 134217728, "node_depth": 64, "total_nodes": 1000000,
        "total_items": 4000000, "string_bytes": 4194304, "array_elements": 4000000,
        "cluster_nesting": 16, "shared_references": 256, "expanded_documents": 1024,
        "expanded_objects": 200000, "expanded_bytes": 268435456, "total_work": 16000000,
        "result_bytes": 16777216,
    }
    values.update(changes)
    return {"revision": "test", "limits": {k: {"value": v} for k, v in values.items()}}


EMPTY_TABLE = {"revision": "empty", "types": []}
