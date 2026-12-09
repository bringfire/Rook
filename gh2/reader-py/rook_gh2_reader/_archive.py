"""The zip container: phases 1 to 6 (description sections 1 and 2).

The archive's bytes are taken once and nothing goes back to the file. The end
record and the directory are read and judged by this code, against the
limits, before a single byte is expanded. ``zipfile`` is not used at all: one
entry's bytes are inflated with ``zlib`` and the output is bounded by the
entry's recorded size.
"""

import hashlib
import os
import struct
import zlib

from ._refusal import refusal

_END = struct.Struct("<4sHHHHIIH")                 # 22 bytes
_RECORD = struct.Struct("<4sHHHHHHIIIHHHHHII")     # 46 bytes
_LOCAL = struct.Struct("<4sHHHHHIIIHH")            # 30 bytes

_READ = 1 << 16        # compressed bytes taken from the source at a time
_PIECE = 1 << 18       # most bytes inflated, or copied, in one step: a step may take twice its bytes

VERSION_SIZE = 25
SUPPORTED_FORMAT = 2
DOCUMENT = b"Document.root"
REQUIREMENTS = b"Requirements.root"
PLUGINS = b"Plugins.txt"
VERSION = b"version"


def _take(file, most, hint=None):
    """At most `most` bytes from where an unbuffered file stands, in one pass over it.

    The size the file reports is only a hint for the space to set aside: what counts is
    what the one pass yields, whether the file grew or shrank in the meantime."""
    if hint is None:
        try:
            hint = os.fstat(file.fileno()).st_size
        except (OSError, ValueError, AttributeError):
            hint = 0
    hint = max(0, min(hint, most))
    data = bytearray(hint)
    got = 0
    with memoryview(data) as view:
        while got < hint:
            count = file.readinto(view[got:])
            if not count:
                break
            got += count
    if got < hint:
        del data[got:]                                      # shorter than it said
        return data
    while got < most:                                       # longer than it said, perhaps
        piece = file.read(min(_PIECE, most - got))
        if not piece:
            break
        data += piece
        got += len(piece)
    return data


class Source:
    """The archive's bytes, taken once (cli.md, "One reading"): given in memory, or the
    first `most + 1` bytes of a file that is read in one pass and closed before anything is
    judged. Everything a result says, its hash and size included, comes from these bytes."""

    def __init__(self, source, most):
        if isinstance(source, bytes):
            self._data = source                             # cannot change: no copy
        elif isinstance(source, (bytearray, memoryview)):
            with memoryview(source) as view:
                self._data = bytes(view.cast("B")[:most + 1])
        else:
            with open(os.fspath(source), "rb", buffering=0) as file:     # OSError leaves from here
                self._data = _take(file, most + 1)
        self._view = memoryview(self._data)
        self.size = len(self._data)

    def read(self, offset, count):
        """Up to `count` bytes at `offset` (fewer only at the end of the archive)."""
        if offset >= self.size or count <= 0:
            return b""
        return bytes(self._view[offset:offset + count])

    def sha256(self):
        return hashlib.sha256(self._view).hexdigest()

    def close(self):
        """Let go of the bytes: nothing is read from a source after this."""
        if self._view is not None:
            self._view.release()
            self._view = None
            self._data = None
            self.size = 0


class Entry:
    __slots__ = ("index", "name", "flags", "method", "crc", "csize", "usize", "offset",
                 "kind", "sha256", "data")


def _kind(name):
    """An entry's kind, decided by its name alone (section 1); None for a name that is
    refused: a `.root` entry that is not one of the two known ones, and any `.data` entry."""
    if name == VERSION:
        return "other"
    if name == DOCUMENT or name == REQUIREMENTS:
        return "node"
    lower = name.lower()
    if lower.endswith(b".root") or lower.endswith(b".data"):
        return None
    if lower.endswith(b".txt"):
        return "text"
    return "other"


def _name_is_safe(name):
    if not name:
        return False
    for b in name:
        if b < 0x20 or b > 0x7E:
            return False
    if name[0] in b"/\\":
        return False
    if len(name) > 1 and name[1] == 0x3A:
        return False
    for segment in name.replace(b"\\", b"/").split(b"/"):
        if segment == b"..":
            return False
    return True


def _data_offset(source, entry, directory_offset):
    """A-10: the offset of the entry's data, or None when its local record does not match."""
    offset = entry.offset
    if offset + _LOCAL.size > directory_offset:
        return None
    head = source.read(offset, _LOCAL.size)
    if len(head) != _LOCAL.size:
        return None
    signature, _needed, flags, method, _time, _date, crc, csize, usize, name_length, extra_length = \
        _LOCAL.unpack(head)
    if signature != b"PK\x03\x04":
        return None
    if (flags, method, crc, csize, usize) != (
            entry.flags, entry.method, entry.crc, entry.csize, entry.usize):
        return None
    if extra_length != 0 or name_length != len(entry.name):
        return None
    start = offset + _LOCAL.size
    if source.read(start, name_length) != entry.name:
        return None
    start += name_length
    if start + entry.csize > directory_offset:
        return None
    return start


def _expand(source, entry, start, keep):
    """A-11. Returns (sha256 hex, the bytes when `keep`) or None when the entry does not
    expand to exactly its recorded size, from exactly its recorded compressed size, with
    its recorded checksum. Never produces more than the recorded size plus one byte."""
    usize = entry.usize
    left = entry.csize
    digest = hashlib.sha256()
    crc = 0
    produced = 0
    out = bytearray(usize) if keep else None
    pos = start
    if entry.method == 0:
        if left != usize:
            return None
        while left:
            piece = source.read(pos, min(left, _PIECE))
            if not piece:
                return None
            crc = zlib.crc32(piece, crc)
            digest.update(piece)
            if keep:
                out[produced:produced + len(piece)] = piece
            produced += len(piece)
            pos += len(piece)
            left -= len(piece)
    else:
        inflater = zlib.decompressobj(-15)
        try:
            while not inflater.eof:
                if not left:
                    return None                     # the stream does not end in its recorded bytes
                data = source.read(pos, min(left, _READ))
                if not data:
                    return None
                pos += len(data)
                left -= len(data)
                while True:
                    cap = min(_PIECE, usize - produced + 1)
                    piece = inflater.decompress(data, cap)
                    if piece:
                        if produced + len(piece) > usize:
                            return None             # more than the recorded size
                        crc = zlib.crc32(piece, crc)
                        digest.update(piece)
                        if keep:
                            out[produced:produced + len(piece)] = piece
                        produced += len(piece)
                    if inflater.eof:
                        break
                    data = inflater.unconsumed_tail
                    if not data and len(piece) < cap:
                        break
        except zlib.error:
            return None
        if left or inflater.unused_data:
            return None                             # recorded bytes the stream did not use
    if produced != usize or (crc & 0xFFFFFFFF) != entry.crc:
        return None
    if keep:
        return digest.hexdigest(), (bytes(out) if usize <= _PIECE else out)
    return digest.hexdigest(), None


class Archive:
    """What phases 1 to 6 leave: the entries in directory order, and the version entry's bytes."""

    __slots__ = ("entries", "version", "size")


def read_archive(source, limits, keep):
    """Phases 1 to 6. `keep` is the set of entry names whose expanded bytes are kept."""
    size = source.size

    # Phase 1 (A-1)
    if size > limits.archive_bytes:
        raise refusal("archive_too_large", limit=limits.archive_bytes)

    # Phase 2: the end record (A-2 to A-5)
    if size < _END.size:
        raise refusal("not_a_zip")
    end_offset = size - _END.size
    signature, disk, directory_disk, entries_here, entries, directory_size, directory_offset, comment = \
        _END.unpack(source.read(end_offset, _END.size))
    if signature != b"PK\x05\x06" or comment != 0 or directory_offset + directory_size != end_offset:
        raise refusal("not_a_zip")
    if directory_size > limits.directory_bytes:
        raise refusal("zip_directory_too_large", size=directory_size, limit=limits.directory_bytes)
    if entries > limits.declared_entries:
        raise refusal("too_many_entries", count=entries, limit=limits.declared_entries)
    if entries > limits.actual_entries:
        raise refusal("too_many_entries", count=entries, limit=limits.actual_entries)
    if disk != 0 or directory_disk != 0 or entries_here != entries:
        raise refusal("zip_unsupported_feature", index=-1, feature="multiple disks")
    if end_offset >= 20 and source.read(end_offset - 20, 4) == b"PK\x06\x07":
        raise refusal("zip_unsupported_feature", index=-1, feature="zip64")

    # Phase 2: the directory as a whole (A-6)
    directory = source.read(directory_offset, directory_size)
    if len(directory) != directory_size:
        raise refusal("not_a_zip")
    records = []
    pos = 0
    for _ in range(entries):
        if pos + _RECORD.size > directory_size:
            raise refusal("not_a_zip")
        fields = _RECORD.unpack_from(directory, pos)
        if fields[0] != b"PK\x01\x02":
            raise refusal("not_a_zip")
        name_length, extra_length, comment_length = fields[10], fields[11], fields[12]
        after = pos + _RECORD.size + name_length + extra_length + comment_length
        if after > directory_size:
            raise refusal("not_a_zip")
        records.append((fields, directory[pos + _RECORD.size:pos + _RECORD.size + name_length]))
        pos = after
    if pos != directory_size:
        raise refusal("not_a_zip")

    # Phase 3: each record in directory order (A-7, A-8, A-9)
    listed = []
    seen = {}
    for index, (fields, name) in enumerate(records):
        (_sig, _made, needed, flags, method, _time, _date, crc, csize, usize,
         _name_length, extra_length, comment_length, disk_start, _internal, _external, offset) = fields
        feature = None
        if flags & 0x0001:
            feature = "encryption"
        elif flags & 0x0008:
            feature = "data descriptor"
        elif flags & ~0x0006:
            feature = "flags"
        elif method not in (0, 8):
            feature = "compression method"
        elif (needed & 0xFF) > 20:
            feature = "version needed"
        elif extra_length != 0:
            feature = "extra field"
        elif comment_length != 0:
            feature = "entry comment"
        elif disk_start != 0:
            feature = "multiple disks"
        if feature is not None:
            raise refusal("zip_unsupported_feature", index=index, feature=feature)
        if not _name_is_safe(name):
            raise refusal("entry_name_unsafe", index=index)
        folded = name.replace(b"\\", b"/").lower()
        if folded in seen:
            raise refusal("entry_name_duplicate", first=seen[folded], second=index)
        seen[folded] = index
        entry = Entry()
        entry.index = index
        entry.name = name
        entry.flags = flags
        entry.method = method
        entry.crc = crc
        entry.csize = csize
        entry.usize = usize
        entry.offset = offset
        entry.kind = _kind(name)
        entry.sha256 = None
        entry.data = None
        listed.append(entry)

    # Phase 4: the version entry, expanded alone (V-1 to V-3)
    version_entry = None
    for entry in listed:
        if entry.name == VERSION:
            version_entry = entry
            break
    if version_entry is None:
        raise refusal("version_entry_missing")
    if version_entry.usize != VERSION_SIZE:
        raise refusal("version_entry_malformed", size=version_entry.usize, expected=VERSION_SIZE)
    start = _data_offset(source, version_entry, directory_offset)
    expanded = None if start is None else _expand(source, version_entry, start, True)
    if expanded is None:
        raise refusal("version_entry_malformed", size=version_entry.usize, expected=VERSION_SIZE)
    version = bytes(expanded[1])
    format_version = struct.unpack_from("<i", version, 0)[0]
    if format_version != SUPPORTED_FORMAT:
        raise refusal("format_version_unsupported", version=format_version)

    # Phase 5: every entry in directory order (A-12, then A-10, then A-11)
    total = 0
    for entry in listed:
        if entry.usize > limits.entry_uncompressed_bytes:
            raise refusal("entry_too_large", index=entry.index, limit=limits.entry_uncompressed_bytes)
        total += entry.usize
        if total > limits.total_uncompressed_bytes:
            raise refusal("archive_expands_too_much", limit=limits.total_uncompressed_bytes)
        start = _data_offset(source, entry, directory_offset)
        expanded = None if start is None else _expand(source, entry, start, entry.name in keep)
        if expanded is None:
            raise refusal("zip_integrity_failure", index=entry.index)
        entry.sha256, entry.data = expanded

    # Phase 6: the entry names
    for entry in listed:
        if entry.kind is None:
            raise refusal("node_entry_unlisted", index=entry.index)
    if not any(entry.name == DOCUMENT for entry in listed):
        raise refusal("document_entry_missing")

    archive = Archive()
    archive.entries = listed
    archive.version = version
    archive.size = size
    return archive
