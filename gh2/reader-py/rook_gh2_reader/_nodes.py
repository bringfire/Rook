"""Node trees: the layout of description section 3 and the tree form.

``parse_tree`` is phase 7: it reads one node entry in byte order, applies
every check of section 3.6 in its stated order, and keeps a compact index of
the nodes (parallel arrays, pre-order) instead of building objects. Items are
not kept: once an entry has passed, they are read again on demand from the
validated bytes. Nothing here recurses on the depth of the tree.
"""

import codecs
import hashlib
import re
import struct
from array import array

from . import _canon
from ._refusal import refusal

_I32 = struct.Struct("<i").unpack_from
_I32X2 = struct.Struct("<ii").unpack_from
_I32X4 = struct.Struct("<4i").unpack_from
_I64 = struct.Struct("<q").unpack_from
_GUID_HEAD = struct.Struct("<IHH").unpack_from

BOOLEAN = 1
BYTE = 2
INTEGER32 = 4
DATETIME64 = 64
GUID128 = 128
FLOAT32 = 512
FLOAT64 = 1024
DECIMAL96 = 2048
COMPLEX128 = 4096
VERSION = 8192
STRING = 16384
FILEPATH = 65536

TYPE_NAMES = {
    BOOLEAN: "Boolean",
    BYTE: "Byte",
    INTEGER32: "Integer32",
    DATETIME64: "DateTime64",
    GUID128: "Guid128",
    FLOAT32: "Float32",
    FLOAT64: "Float64",
    DECIMAL96: "Decimal96",
    COMPLEX128: "Complex128",
    VERSION: "Version",
    STRING: "String",
    FILEPATH: "FilePath",
}

# Stored size of every fixed-size single value.
_FIXED = {
    BOOLEAN: 1, BYTE: 1, INTEGER32: 4, DATETIME64: 8, GUID128: 16, FLOAT32: 4,
    FLOAT64: 8, DECIMAL96: 16, COMPLEX128: 16, VERSION: 16,
}
# Element size of every supported array of fixed-size elements (the code is negative).
_ARRAY_FIXED = {-BOOLEAN: 1, -BYTE: 1, -INTEGER32: 4, -GUID128: 16, -FLOAT32: 4, -FLOAT64: 8}
_STRING_ARRAY = -STRING

LISTED_ELEMENTS = 64      # an array of more elements is given as a count and a digest
_CHUNK = 1 << 16          # characters of output gathered before a chunk is handed on
_SLICE = 1 << 14          # stored bytes of one text turned into output at a time
_BATCH = 4096             # array elements turned into text at a time


class Totals:
    """Counts that run across all node entries of a file, in directory order."""

    __slots__ = ("nodes", "items", "elements")

    def __init__(self):
        self.nodes = 0
        self.items = 0
        self.elements = 0


class Tree:
    """One validated node entry: its bytes and a pre-order index of its nodes."""

    __slots__ = ("data", "count", "off", "index", "items_off", "n_items", "n_children",
                 "next", "end", "cum_items", "cum_elements")

    def subtree_counts(self, k):
        """(nodes, items, array elements, encoded bytes) of node k and everything below it."""
        last = self.next[k]
        return (
            last - k,
            self.cum_items[last] - self.cum_items[k],
            self.cum_elements[last] - self.cum_elements[k],
            self.end[k] - self.off[k],
        )


def _truncated(offset):
    return refusal("tree_truncated", offset=offset)


def _malformed(offset):
    return refusal("tree_malformed", offset=offset)


def is_utf8(raw):
    """Whether the bytes are UTF-8. A long text is tried a slice at a time, so that it is
    never decoded whole: decoded, a text can take four times its bytes."""
    if len(raw) <= _SLICE:
        try:
            raw.decode("utf-8")
        except UnicodeDecodeError:
            return False
        return True
    decoder = codecs.getincrementaldecoder("utf-8")()
    try:
        for at in range(0, len(raw), _SLICE):
            decoder.decode(raw[at:at + _SLICE])
        decoder.decode(b"", True)
    except UnicodeDecodeError:
        return False
    return True


def _long_length(data, pos, n):
    """A length of two to five bytes (the first byte, at pos, has its high bit set)."""
    result = 0
    shift = 0
    for i in range(5):
        if pos >= n:
            raise _truncated(pos)
        b = data[pos]
        pos += 1
        if i == 4:
            if b > 7:
                raise _malformed(pos - 1)
            return result | (b << 28), pos
        if b < 0x80:
            return result | (b << shift), pos
        result |= (b & 0x7F) << shift
        shift += 7
    raise AssertionError("unreachable")


def _check_text(data, pos, n, string_bytes):
    """Validate one text at pos; return the offset after it."""
    if pos >= n:
        raise _truncated(pos)
    ln = data[pos]
    if ln < 0x80:
        pos += 1
    else:
        ln, pos = _long_length(data, pos, n)
    if ln > string_bytes:
        raise refusal("string_too_long", size=ln, limit=string_bytes)
    if ln > n - pos:
        raise refusal("count_out_of_range", count=ln, offset=pos)
    end = pos + ln
    if ln:
        raw = data[pos:end]
        if not raw.isascii() and not is_utf8(raw):
            raise refusal("string_not_utf8", offset=pos)
    return end


def _check_path(data, pos, n, string_bytes, array_elements):
    """Validate one stored path (section 3.5). Returns (the offset after it, its folders)."""
    elements = 0
    for _ in (0, 1):
        if pos >= n:
            raise _truncated(pos)
        present = data[pos]
        if present > 1:
            raise _malformed(pos)
        pos += 1
        if present:
            if pos + 4 > n:
                raise _truncated(n)
            # the folder count is checked like an array count (3.6 rule 5)
            folders = _I32(data, pos)[0]
            if folders < 0:
                raise _malformed(pos)
            if folders > array_elements:
                raise refusal("array_too_long", count=folders, limit=array_elements)
            pos += 4
            if folders > n - pos:
                raise refusal("count_out_of_range", count=folders, offset=pos - 4)
            elements += folders
            left = folders + 2          # the folders, the file name, the extension
            while left:
                if pos >= n:
                    raise _truncated(pos)
                if data[pos]:
                    pos = _check_text(data, pos, n, string_bytes)
                else:
                    pos += 1            # an empty text
                left -= 1
    return pos, elements


def _read_items(data, pos, n, count, string_bytes, array_elements):
    """Validate the `count` items that begin at pos. Returns (offset after them, elements):
    the elements are array elements and the folders of stored paths."""
    elements = 0
    prev_name = None
    prev_index = 0
    fixed = _FIXED
    array_fixed = _ARRAY_FIXED
    for _ in range(count):
        # name: a text (3.6 rule 3)
        if pos >= n:
            raise _truncated(pos)
        ln = data[pos]
        if ln < 0x80:
            pos += 1
        else:
            ln, pos = _long_length(data, pos, n)
        if ln > string_bytes:
            raise refusal("string_too_long", size=ln, limit=string_bytes)
        if ln > n - pos:
            raise refusal("count_out_of_range", count=ln, offset=pos)
        end = pos + ln
        name = data[pos:end]
        if not name.isascii() and not is_utf8(name):
            raise refusal("string_not_utf8", offset=pos)
        pos = end
        # index, then (name, index) against the preceding item
        if pos + 4 > n:
            raise _truncated(n)
        index = _I32(data, pos)[0]
        if index < -1:
            raise _malformed(pos)
        if prev_name is not None:
            if name == prev_name:
                if index == prev_index:
                    raise refusal("duplicate_name_index", offset=pos)
                if index < prev_index:
                    raise _malformed(pos)
            elif name < prev_name:
                raise _malformed(pos)
        prev_name = name
        prev_index = index
        pos += 4
        # type code
        if pos + 4 > n:
            raise _truncated(n)
        code = _I32(data, pos)[0]
        pos += 4
        size = fixed.get(code)
        if size is not None:
            if pos + size > n:
                raise _truncated(n)
            if code == BOOLEAN:
                if data[pos] > 1:
                    raise _malformed(pos)
            elif code == VERSION:
                if min(_I32X4(data, pos)) < 0:
                    raise _malformed(pos)
            pos += size
        elif code == STRING:
            pos = _check_text(data, pos, n, string_bytes)
        elif code == FILEPATH:
            pos, folders = _check_path(data, pos, n, string_bytes, array_elements)
            elements += folders
        elif code == _STRING_ARRAY or code in array_fixed:
            # an array (3.6 rule 5)
            if pos + 4 > n:
                raise _truncated(n)
            c = _I32(data, pos)[0]
            if c < 0:
                raise _malformed(pos)
            if c > array_elements:
                raise refusal("array_too_long", count=c, limit=array_elements)
            pos += 4
            if c > n - pos:
                raise refusal("count_out_of_range", count=c, offset=pos - 4)
            if code == _STRING_ARRAY:
                for _ in range(c):
                    pos = _check_text(data, pos, n, string_bytes)
            else:
                size = array_fixed[code] * c
                if size > n - pos:
                    raise _truncated(n)
                if code == -BOOLEAN and c:
                    block = bytes(data[pos:pos + size])
                    if block.translate(None, b"\x00\x01"):
                        bad = next(i for i, b in enumerate(block) if b > 1)
                        raise _malformed(pos + bad)
                pos += size
            elements += c
        else:
            raise refusal("value_type_unsupported", type=code, offset=pos - 4)
    return pos, elements


def parse_tree(data, limits, totals):
    """Phase 7 for one node entry. Returns its Tree, or raises the refusal 3.6 gives."""
    n = len(data)
    node_depth = limits.node_depth
    total_nodes = limits.total_nodes
    total_items = limits.total_items
    string_bytes = limits.string_bytes
    array_elements = limits.array_elements

    off = array("I")
    index_of = array("i")
    items_off = array("I")
    n_items = array("I")
    n_children = array("I")
    nxt = array("I")
    end_of = array("I")
    cum_items = array("I")
    cum_elements = array("I")

    # A frame is an open node that still has children to read:
    # [node id, children left, the preceding child's name, the preceding child's index]
    stack = []
    pos = 0
    depth = 1
    items_here = 0
    elements_here = 0
    totals.nodes += 1                      # the root counts as one
    while True:
        # --- a node at `depth` (3.6 rule 1) ---
        if depth > node_depth:
            raise refusal("tree_too_deep", limit=node_depth)
        start = pos
        if pos >= n:
            raise _truncated(pos)
        if data[pos] != 2:
            raise _malformed(pos)
        pos += 1
        if pos >= n:
            raise _truncated(pos)
        ln = data[pos]
        if ln < 0x80:
            pos += 1
        else:
            ln, pos = _long_length(data, pos, n)
        if ln > string_bytes:
            raise refusal("string_too_long", size=ln, limit=string_bytes)
        if ln > n - pos:
            raise refusal("count_out_of_range", count=ln, offset=pos)
        end = pos + ln
        name = data[pos:end]
        if not name.isascii() and not is_utf8(name):
            raise refusal("string_not_utf8", offset=pos)
        pos = end
        if pos + 4 > n:
            raise _truncated(n)
        index = _I32(data, pos)[0]
        if index < -1:
            raise _malformed(pos)
        if stack:
            frame = stack[-1]
            prev_name = frame[2]
            if prev_name is not None:
                if name == prev_name:
                    if index == frame[3]:
                        raise refusal("duplicate_name_index", offset=pos)
                    if index < frame[3]:
                        raise _malformed(pos)
                elif name < prev_name:
                    raise _malformed(pos)
            frame[2] = name
            frame[3] = index
        pos += 4
        if pos >= n:
            raise _truncated(pos)
        if data[pos] != 0:
            raise _malformed(pos)
        pos += 1
        # --- the counts (3.6 rule 2) ---
        if pos + 4 > n:
            raise _truncated(n)
        ni = _I32(data, pos)[0]
        if ni < 0:
            raise _malformed(pos)
        if totals.items + ni > total_items:
            raise refusal("tree_too_many_items", limit=total_items)
        pos += 4
        if ni > n - pos:
            raise refusal("count_out_of_range", count=ni, offset=pos - 4)
        totals.items += ni
        if pos + 4 > n:
            raise _truncated(n)
        nc = _I32(data, pos)[0]
        if nc < 0:
            raise _malformed(pos)
        if totals.nodes + nc > total_nodes:
            raise refusal("tree_too_many_nodes", limit=total_nodes)
        pos += 4
        if nc > n - pos:
            raise refusal("count_out_of_range", count=nc, offset=pos - 4)
        totals.nodes += nc

        node = len(off)
        off.append(start)
        index_of.append(index)
        items_off.append(pos)
        n_items.append(ni)
        n_children.append(nc)
        nxt.append(0)
        end_of.append(0)
        cum_items.append(items_here)
        cum_elements.append(elements_here)

        # --- its items (3.6 rules 4 and 5) ---
        if ni:
            pos, more = _read_items(data, pos, n, ni, string_bytes, array_elements)
            items_here += ni
            elements_here += more

        # --- its children, each wholly before the next ---
        if nc:
            stack.append([node, nc, None, 0])
            depth += 1
            continue
        end_of[node] = pos
        nxt[node] = node + 1
        while stack:
            frame = stack[-1]
            frame[1] -= 1
            if frame[1]:
                break
            stack.pop()
            depth -= 1
            end_of[frame[0]] = pos
            nxt[frame[0]] = len(off)
        if not stack:
            break
    if pos != n:
        raise refusal("tree_trailing_bytes", count=n - pos)
    totals.elements += elements_here

    cum_items.append(items_here)
    cum_elements.append(elements_here)
    tree = Tree()
    tree.data = data
    tree.count = len(off)
    tree.off = off
    tree.index = index_of
    tree.items_off = items_off
    tree.n_items = n_items
    tree.n_children = n_children
    tree.next = nxt
    tree.end = end_of
    tree.cum_items = cum_items
    tree.cum_elements = cum_elements
    return tree


# --- reading a validated tree again ------------------------------------------------


def _length_at(data, pos):
    b = data[pos]
    if b < 0x80:
        return b, pos + 1
    result = b & 0x7F
    shift = 7
    pos += 1
    while True:
        b = data[pos]
        pos += 1
        if b < 0x80:
            return result | (b << shift), pos
        result |= (b & 0x7F) << shift
        shift += 7


def _skip_path(data, pos):
    for _ in (0, 1):
        present = data[pos]
        pos += 1
        if present:
            left = _I32(data, pos)[0] + 2
            pos += 4
            while left:
                ln, pos = _length_at(data, pos)
                pos += ln
                left -= 1
    return pos


def _skip_value(data, pos, code):
    size = _FIXED.get(code)
    if size is not None:
        return pos + size
    if code == STRING:
        ln, pos = _length_at(data, pos)
        return pos + ln
    if code == FILEPATH:
        return _skip_path(data, pos)
    count = _I32(data, pos)[0]
    pos += 4
    if code == _STRING_ARRAY:
        for _ in range(count):
            ln, pos = _length_at(data, pos)
            pos += ln
        return pos
    return pos + count * _ARRAY_FIXED[code]


def node_name(tree, k):
    """The name of node k, as its stored bytes."""
    data = tree.data
    ln, pos = _length_at(data, tree.off[k] + 1)
    return bytes(data[pos:pos + ln])


def iter_children(tree, k):
    """The ids of node k's children, in file order."""
    nxt = tree.next
    child = k + 1
    for _ in range(tree.n_children[k]):
        yield child
        child = nxt[child]


def iter_items(tree, k):
    """Node k's items in file order: (name bytes, index, type code, offset of the value)."""
    data = tree.data
    pos = tree.items_off[k]
    for _ in range(tree.n_items[k]):
        ln, pos = _length_at(data, pos)
        name = bytes(data[pos:pos + ln])
        pos += ln
        index, code = _I32X2(data, pos)
        pos += 8
        yield name, index, code, pos
        pos = _skip_value(data, pos, code)


def read_int32(data, pos):
    return _I32(data, pos)[0]


def read_string(data, pos):
    """A stored String, as its bytes."""
    ln, pos = _length_at(data, pos)
    return bytes(data[pos:pos + ln])


def guid_text(data, pos):
    """A stored Guid128 in lower-case 8-4-4-4-12 form."""
    a, b, c = _GUID_HEAD(data, pos)
    return "%08x-%04x-%04x-%s-%s" % (
        a, b, c, bytes(data[pos + 8:pos + 10]).hex(), bytes(data[pos + 10:pos + 16]).hex())


# A stored text is valid UTF-8 (phase 7), and every character JSON escapes is one ASCII
# byte that never occurs inside a longer character. So a text is escaped as bytes, without
# decoding it: the backslash first, then each of the others, by its shared escape.
_NEEDS_ESCAPE = re.compile(rb'[\x00-\x1f"\\]').search
_ESCAPE_BYTES = [(b"\\", b"\\\\")] + [
    (bytes([c]), _canon.escaped(chr(c)).encode("ascii")) for c in list(range(0x20)) + [0x22]]


def escaped_bytes(raw):
    """UTF-8 bytes as they stand between the quotes of their canonical JSON text."""
    if _NEEDS_ESCAPE(raw) is None:
        return raw
    for plain, escape in _ESCAPE_BYTES:
        if plain in raw:
            raw = raw.replace(plain, escape)
    return raw


def _escaped_slices(data, pos, end):
    """The stored bytes data[pos:end] as they stand between the quotes of a JSON string, in
    pieces of whole characters, each from at most `_SLICE` stored bytes. An escaped text can
    be six times its stored bytes; it is never held whole."""
    while pos < end:
        stop = min(pos + _SLICE, end)
        while stop < end and (data[stop] & 0xC0) == 0x80:
            stop -= 1                          # not inside a character
        yield escaped_bytes(data[pos:stop])
        pos = stop


def _texts_bytes(data, pos, count, separator):
    """The canonical JSON texts of the `count` stored texts that begin at pos, with
    `separator` between them, as UTF-8 pieces of bounded size."""
    out = []
    size = 0
    for done in range(count):
        ln, pos = _length_at(data, pos)
        end = pos + ln
        out.append(separator + b'"' if done else b'"')
        if ln <= _SLICE:
            if ln:
                out.append(escaped_bytes(data[pos:end]))
            size += ln + 3
        else:
            yield b"".join(out)
            yield from _escaped_slices(data, pos, end)
            out = []
            size = 0
        out.append(b'"')
        if size >= _SLICE:
            yield b"".join(out)
            out = []
            size = 0
        pos = end
    if out:
        yield b"".join(out)


def texts_pieces(data, pos, count, separator):
    """The canonical JSON texts of the `count` stored texts that begin at pos, with
    `separator` between them, as pieces of text of bounded size."""
    for piece in _texts_bytes(data, pos, count, separator.encode("ascii")):
        yield str(piece, "utf-8")


def stored_text(data, pos, ln):
    """The canonical JSON text of the ln stored bytes at pos, whole: for a text known to
    be short (at most `_SLICE` bytes)."""
    return '"' + str(escaped_bytes(data[pos:pos + ln]), "utf-8") + '"'


def text_pieces(data, pos, ln):
    """The canonical JSON text of the ln stored bytes at pos, quotes included, in pieces."""
    if ln <= _SLICE:
        yield stored_text(data, pos, ln)
    else:
        yield '"'
        for piece in _escaped_slices(data, pos, pos + ln):
            yield str(piece, "utf-8")
        yield '"'


def path_pieces(data, pos, tail="}"):
    """The tree form of the stored path at pos, `{"absolute": form|null, "relative": form|null`
    followed by `tail`, as pieces of canonical JSON text. Neither the folders nor the text
    of one of them is ever gathered: a path may hold as many folders as its entry has
    bytes, and each may be as long as a text may be."""
    lead = '{"absolute":'
    for _ in (0, 1):
        present = data[pos]
        pos += 1
        if not present:
            yield lead + "null"
        else:
            count = _I32(data, pos)[0]
            pos += 4
            folders_at = pos
            left = count
            while left:                        # the file name and extension come after the folders
                ln, pos = _length_at(data, pos)
                pos += ln
                left -= 1
            file_at = pos
            ln, pos = _length_at(data, pos)
            pos += ln
            extension_at = pos
            ln, pos = _length_at(data, pos)
            pos += ln
            yield lead + '{"extension":'
            yield from texts_pieces(data, extension_at, 1, "")
            yield ',"file":'
            yield from texts_pieces(data, file_at, 1, "")
            yield ',"folders":['
            yield from texts_pieces(data, folders_at, count, ",")
            yield "]}"
        lead = ',"relative":'
    yield tail


def path_forms(data, pos):
    """(absolute form present, relative form present) of the stored path at pos."""
    absolute = data[pos]
    pos += 1
    if absolute:
        left = _I32(data, pos)[0] + 2
        pos += 4
        while left:
            ln, pos = _length_at(data, pos)
            pos += ln
            left -= 1
    return bool(absolute), bool(data[pos])


# --- the tree form of values ------------------------------------------------------


def digest_of_texts(texts):
    """SHA-256 over the texts' UTF-8 bytes joined by one line feed, none after the last.
    For short texts only (numbers, GUIDs, hexadecimal): they are gathered by the batch."""
    h = hashlib.sha256()
    first = True
    batch = []
    for text in texts:
        batch.append(text)
        if len(batch) >= _BATCH:
            joined = "\n".join(batch)
            h.update((joined if first else "\n" + joined).encode("utf-8"))
            first = False
            batch = []
    if batch:
        joined = "\n".join(batch)
        h.update((joined if first else "\n" + joined).encode("utf-8"))
    return h.hexdigest()


def _digest_of_stored_texts(data, pos, count):
    """The digest of a String array: the hash is fed as the texts are produced, a slice at a
    time, so that neither the texts nor the escaped form of one of them is held."""
    h = hashlib.sha256()
    for piece in _texts_bytes(data, pos, count, b"\n"):
        h.update(piece)
    return h.hexdigest()


def _element_texts(data, pos, code, count):
    """The canonical JSON texts of the elements of an array of fixed-size elements, in
    stored order (code is negative)."""
    size = _ARRAY_FIXED[code]
    done = 0
    while done < count:
        m = min(_BATCH, count - done)
        if code == -INTEGER32:
            for v in struct.unpack_from("<%di" % m, data, pos):
                yield str(v)
        elif code == -BOOLEAN:
            for b in bytes(data[pos:pos + m]):
                yield "true" if b else "false"
        elif code == -GUID128:
            for p in range(pos, pos + m * 16, 16):
                yield '"' + guid_text(data, p) + '"'
        else:                              # Float32, Float64: the stored bytes in hexadecimal
            block = bytes(data[pos:pos + m * size]).hex()
            width = size * 2
            for p in range(0, m * width, width):
                yield '"' + block[p:p + width] + '"'
        pos += m * size
        done += m


def _short_value_text(data, pos, code):
    """The canonical JSON text of a value that holds no stored text: every type but String,
    String[] and FilePath. Its length is bounded by the format, not by the input."""
    if code == BOOLEAN:
        return "true" if data[pos] else "false"
    if code == BYTE:
        return str(data[pos])
    if code == INTEGER32:
        return str(_I32(data, pos)[0])
    if code == GUID128:
        return '"' + guid_text(data, pos) + '"'
    if code == DATETIME64:
        return '"%d"' % _I64(data, pos)[0]
    if code == VERSION:
        return '"%d.%d.%d.%d"' % _I32X4(data, pos)
    size = _FIXED.get(code)
    if size is not None:                   # Float32, Float64, Decimal96, Complex128
        return '"' + bytes(data[pos:pos + size]).hex() + '"'
    count = _I32(data, pos)[0]
    pos += 4
    if code == -BYTE:
        with memoryview(data) as view:
            return '{"length":%d,"sha256":"%s"}' % (
                count, hashlib.sha256(view[pos:pos + count]).hexdigest())
    if count <= LISTED_ELEMENTS:
        return "[" + ",".join(_element_texts(data, pos, code, count)) + "]"
    return '{"count":%d,"sha256":"%s"}' % (
        count, digest_of_texts(_element_texts(data, pos, code, count)))


def value_pieces(data, pos, code):
    """The canonical JSON text of the value stored at pos (canonical-form sections 2 and 3),
    as pieces of bounded size: a stored text is given a slice at a time."""
    if code == STRING:
        ln, pos = _length_at(data, pos)
        yield from text_pieces(data, pos, ln)
    elif code == FILEPATH:
        yield from path_pieces(data, pos)
    elif code == _STRING_ARRAY:
        count = _I32(data, pos)[0]
        pos += 4
        if count <= LISTED_ELEMENTS:
            yield "["
            yield from texts_pieces(data, pos, count, ",")
            yield "]"
        else:
            yield '{"count":%d,"sha256":"%s"}' % (count, _digest_of_stored_texts(data, pos, count))
    else:
        yield _short_value_text(data, pos, code)


def value_text(data, pos, code):
    """The canonical JSON text of the value stored at pos, whole. For values known to be
    short; the tree form is written with `value_pieces`."""
    if code == STRING or code == FILEPATH or code == _STRING_ARRAY:
        return "".join(value_pieces(data, pos, code))
    return _short_value_text(data, pos, code)


def node_chunks(tree):
    """The tree form of a node entry's root node, as pieces of canonical JSON text. No piece
    is longer than a few times `_CHUNK`: what a text gives is handed on a slice at a time."""
    data = tree.data
    names = TYPE_NAMES
    out = []
    size = 0
    open_children = []                     # children still to come, for every open "nodes" list
    n_children = tree.n_children
    n_items = tree.n_items
    items_off = tree.items_off
    index_of = tree.index
    off = tree.off
    for k in range(tree.count):
        out.append('{"index":%d,"items":[' % index_of[k])
        pos = items_off[k]
        lead = '{"array":'
        for _ in range(n_items[k]):
            ln, pos = _length_at(data, pos)
            name_at = pos
            pos += ln
            index, code = _I32X2(data, pos)
            pos += 8
            head = '%s%s,"index":%d,"name":' % (lead, "true" if code < 0 else "false", index)
            lead = ',{"array":'
            kind = ',"type":"%s","value":' % names[-code if code < 0 else code]
            if ln <= _SLICE:
                head += stored_text(data, name_at, ln) + kind
            else:                          # a long name
                out.append(head)
                yield "".join(out)
                yield from text_pieces(data, name_at, ln)
                out = []
                size = 0
                head = kind
            if code == STRING or code == FILEPATH or code == _STRING_ARRAY:
                out.append(head)
                size += len(head)
                for piece in value_pieces(data, pos, code):
                    out.append(piece)
                    size += len(piece)
                    if size >= _CHUNK:
                        yield "".join(out)
                        out = []
                        size = 0
                out.append("}")
            else:
                piece = head + _short_value_text(data, pos, code) + "}"
                out.append(piece)
                size += len(piece)
            if size >= _CHUNK:
                yield "".join(out)
                out = []
                size = 0
            pos = _skip_value(data, pos, code)
        ln, name_at = _length_at(data, off[k] + 1)
        if ln <= _SLICE:
            piece = '],"name":%s,"nodes":[' % stored_text(data, name_at, ln)
            out.append(piece)
            size += len(piece) + 32
        else:                              # a long name
            out.append('],"name":')
            yield "".join(out)
            yield from text_pieces(data, name_at, ln)
            out = [',"nodes":[']
            size = 0
        if n_children[k]:
            open_children.append(n_children[k])
        else:
            out.append("]}")
            while open_children:
                open_children[-1] -= 1
                if open_children[-1]:
                    out.append(",")
                    break
                open_children.pop()
                out.append("]}")
        if size >= _CHUNK:
            yield "".join(out)
            out = []
            size = 0
    if out:
        yield "".join(out)
