"""The examined-types table, compiled for the object checks (description section 5).

A path is a tuple of segments ``(name as UTF-8 bytes, has an index)``. The
table writes ``obj/Parameters/in/i[*]``; a node in a file has that path when
its names, from the object's ``obj`` node down, are those names byte for byte
and exactly the ``[*]`` segments carry an index.
"""

import re

KINDS = ("listen", "shout", "data_to_file", "data_from_file", "image", "cluster", "emap_shader")

TYPE_CODES = {
    "Boolean": 1,
    "Byte": 2,
    "Integer32": 4,
    "DateTime64": 64,
    "Guid128": 128,
    "Float32": 512,
    "Float64": 1024,
    "Decimal96": 2048,
    "Complex128": 4096,
    "Version": 8192,
    "String": 16384,
    "FilePath": 65536,
}

P_BLOB = ((b"blob", False),)
P_OBJ = ((b"obj", False),)

_GUID = re.compile(r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")


class InvalidTable(ValueError):
    """The table given is not a valid examined-types table."""


def _text(value, what):
    if not isinstance(value, str):
        raise InvalidTable("%s is not a string" % what)
    try:
        value.encode("utf-8")
    except UnicodeEncodeError:
        raise InvalidTable("%s is not valid text" % what) from None
    return value


def _parse_path(text):
    segments = []
    for part in text.split("/"):
        indexed = part.endswith("[*]")
        name = part[:-3] if indexed else part
        if not name or "[*]" in name:
            raise InvalidTable("a path is not well formed: %s" % text)
        segments.append((name.encode("utf-8"), indexed))
    return tuple(segments)


def path_text(path):
    """A path as the table writes it."""
    return "/".join(
        name.decode("utf-8") + ("[*]" if indexed else "") for name, indexed in path
    )


FIELD_BYTES = 512         # the most bytes of its whole text that `{field}` gives (description 5)


def _bounded(parts):
    """`{field}` from the pieces of its text, as UTF-8: the whole text when that is at most
    `FIELD_BYTES` long; otherwise its longest run of whole characters from the start within
    that many bytes, then the mark and the length of the whole. A name or a key from the
    file can be as long as a text may be: only its first bytes are ever looked at."""
    whole = 0
    for part in parts:
        whole += len(part)
    if whole <= FIELD_BYTES:
        return b"".join(parts).decode("utf-8")
    head = bytearray()
    for part in parts:
        head += part[:FIELD_BYTES + 1 - len(head)]
        if len(head) > FIELD_BYTES:
            break
    end = FIELD_BYTES
    while (head[end] & 0xC0) == 0x80:
        end -= 1                           # not inside a character
    return "%s…(%d bytes)" % (head[:end].decode("utf-8"), whole)


def _path_parts(path):
    parts = []
    for name, indexed in path:
        if parts:
            parts.append(b"/")
        parts.append(name)
        if indexed:
            parts.append(b"[*]")
    return parts


def field_label(path, name, indexed, key=False):
    """`{field}` of a cause for an item or a key: `obj/Nomen | Name`, `obj/CustomValues | key:X`."""
    parts = _path_parts(path)
    parts.append(b" | key:" if key else b" | ")
    parts.append(name)
    if indexed and not key:
        parts.append(b"[*]")
    return _bounded(parts)


def child_label(path):
    """`{field}` of a cause for a child node: `obj/PersistentData (child)`."""
    parts = _path_parts(path)
    parts.append(b" (child)")
    return _bounded(parts)


def _value_types(listed, what):
    if not isinstance(listed, list) or not listed:
        raise InvalidTable("%s has no value types" % what)
    codes = set()
    for entry in listed:
        if not isinstance(entry, str):
            raise InvalidTable("%s has a value type that is not a string" % what)
        array = entry.endswith("[]")
        code = TYPE_CODES.get(entry[:-2] if array else entry)
        if code is None:
            raise InvalidTable("%s has an unknown value type" % what)
        code = -code if array else code
        if code in codes:
            raise InvalidTable("%s lists a value type twice" % what)
        codes.add(code)
    return frozenset(codes)


class NodeSpec:
    """What the table allows in the nodes of one path."""

    __slots__ = ("path", "multiplicity", "store", "keys")

    def __init__(self, path, multiplicity):
        self.path = path
        self.multiplicity = multiplicity
        self.store = {}   # (name bytes, indexed) -> frozenset of type codes (negative: array)
        self.keys = {}    # key bytes -> (frozenset of type codes, frozenset of Typ values)


class Row:
    """One examined type."""

    __slots__ = ("type_id", "kind", "nodes", "traversed", "required")

    def __init__(self, type_id, kind):
        self.type_id = type_id
        self.kind = kind
        self.nodes = {P_BLOB: NodeSpec(P_BLOB, "one"), P_OBJ: NodeSpec(P_OBJ, "one")}
        self.traversed = set()
        # Step 5, in the table's order:
        #   ("item", node path, name, indexed, label)
        #   ("key", node path, key, label)
        #   ("child", parent path, segment, label)
        self.required = []

    def _add_field(self, spec, field, what):
        if not isinstance(field, dict):
            raise InvalidTable("%s is not an object" % what)
        name = _text(field.get("name"), what + " name")
        if not name:
            raise InvalidTable("%s has an empty name" % what)
        raw = name.encode("utf-8")
        indexed = field.get("indexed")
        if indexed is not True and indexed is not False:
            raise InvalidTable("%s has no indexed flag" % what)
        channel = field.get("channel")
        presence = field.get("presence")
        if presence not in ("always", "optional"):
            raise InvalidTable("%s has an unknown presence" % what)
        codes = _value_types(field.get("value_types"), what)
        if channel == "store":
            key = (raw, indexed)
            if key in spec.store:
                raise InvalidTable("%s is listed twice" % what)
            spec.store[key] = codes            # a `typ` member on a store field is ignored
            if presence == "always":
                self.required.append(
                    ("item", spec.path, raw, indexed, field_label(spec.path, raw, indexed)))
        elif channel == "keyed-bag":
            typ = field.get("typ")
            if not isinstance(typ, list) or not typ or any(type(t) is not int for t in typ):
                raise InvalidTable("%s has no Typ values" % what)
            if len(set(typ)) != len(typ):
                raise InvalidTable("%s lists a Typ value twice" % what)
            if indexed or raw in spec.keys:
                raise InvalidTable("%s is listed twice or carries an index" % what)
            spec.keys[raw] = (codes, frozenset(typ))
            if presence == "always":
                self.required.append(
                    ("key", spec.path, raw, field_label(spec.path, raw, False, key=True)))
        else:
            raise InvalidTable("%s has an unknown channel" % what)


class Table:
    """The compiled table: ``rows`` by lower-case type id text."""

    __slots__ = ("revision", "rows")

    def __init__(self, data):
        if not isinstance(data, dict):
            raise InvalidTable("the table is not a JSON object")
        self.revision = _text(data.get("revision"), "the table's revision")
        types = data.get("types")
        if not isinstance(types, list):
            raise InvalidTable("the table has no array named types")
        self.rows = {}
        for entry in types:
            row = self._row(entry)
            if row.type_id in self.rows:
                raise InvalidTable("a type is listed twice")
            self.rows[row.type_id] = row

    @staticmethod
    def _row(entry):
        if not isinstance(entry, dict):
            raise InvalidTable("a type is not an object")
        type_id = entry.get("type_id")
        if not isinstance(type_id, str) or not _GUID.fullmatch(type_id):
            raise InvalidTable("a type has no lower-case GUID as its type_id")
        kind = entry.get("kind")
        if kind not in KINDS:
            raise InvalidTable("type %s has an unknown kind" % type_id)
        row = Row(type_id, kind)
        fields = entry.get("fields")
        children = entry.get("children")
        traversed = entry.get("traversed_children")
        if not isinstance(fields, list) or not isinstance(children, list) or not isinstance(traversed, list):
            raise InvalidTable("type %s lacks fields, children or traversed_children" % type_id)
        for field in fields:
            what = "a field of type %s" % type_id
            if not isinstance(field, dict):
                raise InvalidTable("%s is not an object" % what)
            path = field.get("path")
            if path == "blob":
                spec = row.nodes[P_BLOB]
            elif path == "obj":
                spec = row.nodes[P_OBJ]
            else:
                raise InvalidTable("%s is at neither blob nor obj" % what)
            row._add_field(spec, field, what)
        for child in children:
            what = "a child of type %s" % type_id
            if not isinstance(child, dict):
                raise InvalidTable("%s is not an object" % what)
            path = _parse_path(_text(child.get("path"), what + " path"))
            if len(path) < 2 or path[0] != P_OBJ[0] or path in row.nodes:
                raise InvalidTable("%s has a path that is not below obj, or is listed twice" % what)
            multiplicity = child.get("multiplicity")
            if multiplicity not in ("one", "optional", "indexed"):
                raise InvalidTable("%s has an unknown multiplicity" % what)
            # "A path that ends in [*] is always indexed", and `indexed` is "each with an index"
            if (multiplicity == "indexed") != path[-1][1]:
                raise InvalidTable("%s has a multiplicity that does not go with its path" % what)
            child_fields = child.get("fields")
            if not isinstance(child_fields, list):
                raise InvalidTable("%s has no fields" % what)
            spec = NodeSpec(path, multiplicity)
            row.nodes[path] = spec
            if multiplicity == "one":
                row.required.append(("child", path[:-1], path[-1], child_label(path)))
            for field in child_fields:
                row._add_field(spec, field, what + " field")
        for text in traversed:
            path = _parse_path(_text(text, "a traversed child of type %s" % type_id))
            if len(path) < 2 or path[0] != P_OBJ[0]:
                raise InvalidTable("a traversed child of type %s is not below obj" % type_id)
            if path in row.traversed:
                raise InvalidTable("a traversed child of type %s is listed twice" % type_id)
            if path in row.nodes:
                raise InvalidTable("a path of type %s is both a child and a traversed child" % type_id)
            row.traversed.add(path)
        # Nothing below a traversed child is judged by the row, so a path that lies below one
        # could never be met: a child path (cli.md), and likewise another traversed path
        # (the text is silent there; this is the reading that refuses more).
        for listed in (row.nodes, row.traversed):
            for path in listed:
                for length in range(2, len(path)):
                    if path[:length] in row.traversed:
                        raise InvalidTable("a path of type %s lies below a traversed child" % type_id)
        return row
