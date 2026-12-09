"""Objects, manifests and work: phases 8 to 10, and the inspection result.

Everything here reads validated trees (``_nodes.Tree``) on demand. Documents
are walked with an explicit stack, depth-first, so that a carried inner
document is judged completely before the next object of its carrier's list
(description section 5, "Order across the file").

What is kept is offsets into the entries' bytes, not copies: an object is two
offsets and a flag, a manifest is read again when the result is written. The
result is produced in pieces for the same reason.
"""

import codecs
import re
from array import array

from . import _archive, _canon
from ._nodes import (
    BOOLEAN, FILEPATH, GUID128, INTEGER32, STRING, VERSION,
    guid_text, iter_children, iter_items, node_name, path_forms, path_pieces, read_int32,
    read_string, stored_text, text_pieces, value_pieces,
)
from ._refusal import refusal
from ._table import P_BLOB, P_OBJ, child_label, field_label

SCHEMA = "rook.gh2.inspection/2"
_BATCH = 2048
_CHUNK = 1 << 16          # characters of output gathered before a piece is handed on
_SHORT = 1 << 14          # a stored text of more bytes than this is written a slice at a time

_BAG = b"CustomValues"
_P_BAG = P_OBJ + ((_BAG, False),)


class _Doc:
    """One stored document: the root, or a document a cluster carries."""

    __slots__ = ("path", "node", "nesting", "no", "references", "base", "extra", "number",
                 "height", "inner_hash")

    def __init__(self, path, node, nesting):
        self.path = path
        self.node = node
        self.nesting = nesting            # of its list: 0 for the root document's (C-5)
        self.no = 0                       # its objects
        self.references = 1               # the objects bound to it, the carrier included
        self.base = 0                     # where its objects begin in the walk's object arrays
        # what the documents its objects carry or are bound to add to its own six counts
        # (canonical-form section 4); kept while the document can still be bound to
        self.extra = None
        self.number = 0                   # its place in the walk's documents (pre-order)
        self.height = 1                   # 1, or 1 + the greatest height it carries or is bound to
        self.inner_hash = None            # lowercase GUID string on carried inner docs


class _Walk:
    """What phase 8 gathers. Objects are in the order of the result's `objects`: a document's
    slots are reserved when the document is entered, and documents are entered in pre-order."""

    __slots__ = ("docs", "type_pos", "instance_pos", "obj_node", "examined", "bound", "unexamined",
                 "root_extra")

    def __init__(self):
        self.docs = []
        self.type_pos = array("I")        # per object: where its type id is stored
        self.instance_pos = array("I")    # per object: where its instance id is stored
        self.obj_node = array("I")        # per object: its `obj` node
        self.examined = bytearray()       # per object: 1 when its type is in the table
        # per object: 0 when it has no InnerDocumentHash, else 2 * (number of the document it
        # is bound to) + 1, + 1 more when it carries that document
        self.bound = array("q")
        self.unexamined = {}              # raw type id -> stored objects of that type
        self.root_extra = None            # what the root document's `extra` came to


class _Frame:
    __slots__ = ("doc", "blob", "i", "carriers")

    def __init__(self, doc, blob):
        self.doc = doc
        self.blob = blob                  # the next blob node to judge
        self.i = 0                        # its index
        # hash bytes -> the document an object of this list carries under it: the objects
        # before the one being judged, and the one whose document is being walked
        self.carriers = {}


def _malformed(index, doc):
    return refusal("object_malformed", index=index, doc=doc)


def _raw_guid(text):
    b = bytes.fromhex(text.replace("-", ""))
    return b[3::-1] + b[5:3:-1] + b[7:5:-1] + b[8:]


# --- documents (D-1 to D-3) ----------------------------------------------------------


def _enter(tree, walk, doc):
    """D-2 and D-3 for a document node. Returns the frame that walks its objects."""
    objects = None
    for child in iter_children(tree, doc.node):
        if node_name(tree, child) == b"Objects":
            if objects is not None or tree.index[child] != -1:
                raise _malformed(-1, doc.path)
            objects = child
    if objects is None or tree.n_items[objects] != 1:
        raise _malformed(-1, doc.path)
    for name, index, code, pos in iter_items(tree, objects):
        if name != b"No" or index != -1 or code != INTEGER32:
            raise _malformed(-1, doc.path)
        doc.no = read_int32(tree.data, pos)
    if doc.no < 0 or tree.n_children[objects] != doc.no:
        raise _malformed(-1, doc.path)
    position = 0
    for child in iter_children(tree, objects):
        if tree.index[child] != position or node_name(tree, child) != b"blob":
            raise _malformed(-1, doc.path)
        position += 1
    doc.base = len(walk.examined)
    doc.number = len(walk.docs)
    walk.docs.append(doc)
    walk.examined.extend(bytes(doc.no))
    walk.bound.frombytes(bytes(walk.bound.itemsize * doc.no))
    zeros = array("I", bytes(4 * doc.no)) if array("I").itemsize == 4 else array("I", [0]) * doc.no
    walk.type_pos.extend(zeros)
    walk.instance_pos.extend(zeros)
    walk.obj_node.extend(zeros)
    return _Frame(doc, objects + 1)


# --- the keyed bag (K-1 to K-3) --------------------------------------------------------


def _read_bag(tree, node):
    """The keys of a keyed bag in Key order: key bytes -> (Typ, value type code, offset of
    the value), with a type code of None for a key whose value is a child node.
    Returns None when the node breaks K-1, K-2 or K-3."""
    data = tree.data
    count = None
    keys = []
    typs = []
    values = {}
    for name, index, code, pos in iter_items(tree, node):
        if name == b"Key":
            if index != len(keys) or code != STRING:
                return None
            keys.append(read_string(data, pos))
        elif name == b"Typ":
            if index != len(typs) or code != INTEGER32:
                return None
            typs.append(read_int32(data, pos))
        elif name == b"Val":
            if index < 0:
                return None
            values[index] = (code, pos)
        elif name == b"Count":
            if count is not None or index != -1 or code != INTEGER32:
                return None
            count = read_int32(data, pos)
            if count < 0:
                return None
        else:
            return None
    if count is None or len(keys) != count or len(typs) != count:
        return None
    for child in iter_children(tree, node):
        index = tree.index[child]
        if index < 0 or index in values or node_name(tree, child) != b"Val":
            return None
        values[index] = (None, child)
    if len(values) != count:
        return None
    bag = {}
    for i, key in enumerate(keys):
        value = values.get(i)
        if value is None or key in bag:
            return None
        bag[key] = (typs[i], value[0], value[1])
    return bag


# --- an object of an examined type (section 5, steps 1 to 5) ---------------------------


def _object_nodes(tree, blob, obj, row):
    """The object's nodes in file order, never entering a traversed child:
    (node, path, state), state 0 = at a path the table lists (or blob, obj),
    1 = a child the table does not list, 2 = anything below such a child."""
    yield blob, P_BLOB, 0
    nodes = row.nodes
    traversed = row.traversed
    nxt = tree.next
    index_of = tree.index
    open_nodes = []                       # (first node after its subtree, path, state)
    node = obj
    last = nxt[obj]
    while node < last:
        while open_nodes and node >= open_nodes[-1][0]:
            open_nodes.pop()
        if open_nodes:
            _after, parent_path, parent_state = open_nodes[-1]
            path = parent_path + ((node_name(tree, node), index_of[node] != -1),)
            if path in traversed:
                node = nxt[node]
                continue
            if parent_state:
                state = 2
            else:
                state = 0 if path in nodes else 1
        else:
            path = P_OBJ
            state = 0
        yield node, path, state
        open_nodes.append((nxt[node], path, state))
        node += 1


def _examine(tree, blob, obj, row, index, doc):
    """Steps 1 to 5 for an object of an examined type."""
    data = tree.data
    specs = row.nodes
    path_failure = False                  # step 2
    wrong_type = None                     # step 3: the first field, as the cause names it
    unexpected = None                     # step 4
    occurrences = {}                      # path -> the listed nodes at it, in file order
    present = {}                          # listed node -> its (name, indexed) pairs, or its bag

    for node, path, state in _object_nodes(tree, blob, obj, row):
        bag = None
        is_bag = node_name(tree, node) == _BAG
        if is_bag:
            bag = _read_bag(tree, node)                     # step 1
            if bag is None:
                raise _malformed(index, doc)
        listed = state == 0
        spec = specs[path] if listed else None
        names = set() if listed and not is_bag else None
        for name, item_index, code, pos in iter_items(tree, node):
            if code == FILEPATH and not path_failure:
                if not path_forms(data, pos)[1]:            # no relative form: step 2
                    path_failure = True
            if names is not None:
                key = (name, item_index != -1)
                allowed = spec.store.get(key)
                if allowed is None:
                    if unexpected is None:
                        unexpected = field_label(path, name, key[1])
                else:
                    names.add(key)
                    if code not in allowed and wrong_type is None:
                        wrong_type = field_label(path, name, key[1])
        if listed:
            occurrences.setdefault(path, []).append(node)
            if is_bag:
                present[node] = bag
                for key, (typ, code, _pos) in bag.items():
                    if code is None:
                        continue                            # held as a node: an unlisted child, below
                    allowed = spec.keys.get(key)
                    if allowed is None:
                        if unexpected is None:
                            unexpected = field_label(path, key, False, key=True)
                    elif (code not in allowed[0] or typ not in allowed[1]) and wrong_type is None:
                        wrong_type = field_label(path, key, False, key=True)
            else:
                present[node] = names
        elif state == 1 and unexpected is None:
            unexpected = child_label(path)

    if path_failure:
        raise refusal("stored_path_form_unsupported", index=index, doc=doc)
    if wrong_type is not None:
        raise refusal("examined_field_wrong_type", index=index, doc=doc, field=wrong_type)
    if unexpected is not None:
        raise refusal("examined_field_unexpected", index=index, doc=doc, field=unexpected)

    # Step 5, in the table's order.
    for required in row.required:
        what = required[0]
        missing = False
        if what == "item":
            _w, path, name, indexed, label = required
            for node in occurrences.get(path, ()):
                held = present[node]
                if isinstance(held, dict) or (name, indexed) not in held:
                    missing = True
                    break
        elif what == "key":
            _w, path, key, label = required
            for node in occurrences.get(path, ()):
                held = present[node]
                if not isinstance(held, dict) or key not in held:
                    missing = True
                    break
        else:
            _w, path, segment, label = required
            for node in occurrences.get(path, ()):
                for child in iter_children(tree, node):
                    if (tree.index[child] != -1) == segment[1] and node_name(tree, child) == segment[0]:
                        break
                else:
                    missing = True
                    break
        if missing:
            raise refusal("examined_field_missing", index=index, doc=doc, field=label)


# --- what an examined object declares (canonical-form section 4) -------------------------
#
# Nothing of it is kept while the file is judged: an object is remembered by its `obj`
# node, and its members are read again from the validated bytes when the result is written.
# A stored text goes out a slice at a time, never decoded or escaped as a whole.

# kind -> the members of its own: (member, key of the bag, value type)
_MEMBERS = {
    "shout": (("stream_backup", b"StreamBackup", BOOLEAN), ("stream_data", b"StreamData", BOOLEAN),
              ("stream_path", b"StreamPath", STRING)),
    "data_to_file": (("file_path", b"FilePath", STRING), ("overwrite", b"Overwrite", BOOLEAN)),
    "image": (("image_uri", b"ImageUri", STRING),),
    "cluster": (),
}
_SLOT_KEYS = ((b"SlotA", b"SourceA"), (b"SlotB", b"SourceB"), (b"SlotC", b"SourceC"))


def _key_pieces(data, bag, key, code):
    """The canonical JSON text of a key's stored value when it has the given type, else
    `null`, as pieces."""
    held = bag.get(key) if bag is not None else None
    if held is None or held[1] != code:
        yield "null"
    elif code == BOOLEAN:
        yield "true" if data[held[2]] else "false"
    elif code == INTEGER32:
        yield "%d" % read_int32(data, held[2])
    else:
        yield from value_pieces(data, held[2], STRING)


def _listen_slots(data, slots):
    yield "["
    lead = ""
    for slot, pos in slots:
        yield lead
        lead = ","
        yield from path_pieces(data, pos, ',"slot":%d}' % slot)
    yield "]"


def _file_slots(data, bag):
    yield "["
    lead = '{"path":'
    for slot, (primary_key, legacy_key) in enumerate(_SLOT_KEYS):
        held = bag.get(primary_key) if bag is not None else None
        if held is None or held[1] != STRING:
            held = bag.get(legacy_key) if bag is not None else None
        if held is None or held[1] != STRING:
            continue
        yield lead
        lead = ',{"path":'
        yield from value_pieces(data, held[2], STRING)
        yield ',"slot":%d}' % slot
    yield "]"


def _item_pieces(tree, obj, target_name, expected_code):
    """Canonical JSON pieces for the first un-indexed item of `obj` matching name & code, or 'null'."""
    data = tree.data
    for name, item_index, code, pos in iter_items(tree, obj):
        if item_index == -1 and code == expected_code and name == target_name:
            if code == INTEGER32:
                yield "%d" % read_int32(data, pos)
            else:
                yield from value_pieces(data, pos, code)
            return
    yield "null"


def _declared_pieces(tree, doc, index, obj, row):
    """One member of `declared`, as pieces of text; its members in sorted order. A member's
    value is its text, or what yields the pieces of its text."""
    data = tree.data
    kind = row.kind
    type_id = row.type_id
    members = [("doc", _canon.jstr(doc.path)), ("index", "%d" % index), ("kind", '"%s"' % kind),
               ("type_id", '"%s"' % type_id)]
    if kind == "listen":
        active = None
        slots = []
        cluster_boundary = None
        fallback_pos = None
        user_pos = None
        for name, item_index, code, pos in iter_items(tree, obj):
            if item_index == -1:
                if name == b"DependencyIndex" and code == INTEGER32:
                    active = read_int32(data, pos)
                elif name == b"ClusterBoundary" and code == INTEGER32:
                    cluster_boundary = read_int32(data, pos)
                elif name == b"FallbackName" and code == STRING and fallback_pos is None:
                    fallback_pos = pos
                elif name == b"UserName" and code == STRING and user_pos is None:
                    user_pos = pos
            elif name == b"Dependency" and code == FILEPATH:
                slots.append((item_index, pos))
        members.append(("active_slot", "null" if active is None else "%d" % active))
        members.append(("cluster_boundary", "null" if cluster_boundary is None else "%d" % cluster_boundary))
        members.append(("fallback_name", "null" if fallback_pos is None else value_pieces(data, fallback_pos, STRING)))
        members.append(("slots", _listen_slots(data, slots)))
        members.append(("user_name", "null" if user_pos is None else value_pieces(data, user_pos, STRING)))
    elif kind == "emap_shader":
        members.append(("environment_map", _item_pieces(tree, obj, b"EnvironmentMap", STRING)))
    else:
        # the other kinds read the object's keyed bag: its child `CustomValues`, without an
        # index, where the table lists that child for the type (it was judged in step 1 then)
        bag = None
        if _P_BAG in row.nodes:
            for child in iter_children(tree, obj):
                if tree.index[child] == -1 and node_name(tree, child) == _BAG:
                    bag = _read_bag(tree, child)
        if kind == "data_from_file":
            members.append(("active_slot", _key_pieces(data, bag, b"ActiveSlot", INTEGER32)))
            members.append(("slots", _file_slots(data, bag)))
        else:
            for member, key, code in _MEMBERS[kind]:
                members.append((member, _key_pieces(data, bag, key, code)))
            if kind == "shout":
                members.append(("cluster_boundary", _item_pieces(tree, obj, b"ClusterBoundary", INTEGER32)))
                members.append(("fallback_name", _item_pieces(tree, obj, b"FallbackName", STRING)))
                members.append(("user_name", _item_pieces(tree, obj, b"UserName", STRING)))
    members.sort(key=lambda pair: pair[0])        # ASCII names: the order of their UTF-16 units
    lead = "{"
    for name, value in members:
        yield '%s"%s":' % (lead, name)
        lead = ","
        if isinstance(value, str):
            yield value
        else:
            yield from value
    yield "}"


_TAU = "τ".encode("utf-8")


def _collect_tau_strings(tree, node, target):
    data = tree.data
    for name, _item_index, code, pos in iter_items(tree, node):
        if code == STRING and name == _TAU:
            target.add(read_string(data, pos).decode("utf-8"))


def _short_escaped(text):
    if len(text) <= _SHORT:
        yield _canon.escaped(text)
        return
    for start in range(0, len(text), _SHORT):
        yield _canon.escaped(text[start:start + _SHORT])


def _yield_path_segment(tree, node):
    yield "/"
    yield from _short_escaped(node_name(tree, node).decode("utf-8"))
    cidx = tree.index[node]
    if cidx >= 0:
        yield "[%d]" % cidx


def _persistent_data_pieces(tree, docs, walk, jstr):
    nxt = tree.next
    obj_node = walk.obj_node
    first_pd = True
    for doc in docs:
        doc_text = jstr(doc.path)
        base = doc.base
        for index in range(doc.no):
            obj = obj_node[base + index]
            obj_end = nxt[obj]
            stack = []
            node = obj + 1
            while node < obj_end:
                while stack and node >= nxt[stack[-1]]:
                    stack.pop()
                cname = node_name(tree, node)
                if cname == b"InnerDocument":
                    node = nxt[node]
                    continue
                if cname == b"PersistentData":
                    tree_set = set()
                    _collect_tau_strings(tree, node, tree_set)
                    twig_set = set()
                    pd_end = nxt[node]
                    desc = node + 1
                    while desc < pd_end:
                        if node_name(tree, desc) == b"InnerDocument":
                            desc = nxt[desc]
                            continue
                        _collect_tau_strings(tree, desc, twig_set)
                        desc += 1
                    tree_list = sorted(tree_set, key=lambda s: s.encode("utf-16-be"))
                    twig_list = sorted(twig_set, key=lambda s: s.encode("utf-16-be"))
                    yield '%s{"doc":%s,"index":%d,"path":"obj' % ("" if first_pd else ",", doc_text, index)
                    first_pd = False
                    for anc in stack:
                        yield from _yield_path_segment(tree, anc)
                    yield from _yield_path_segment(tree, node)
                    yield '","tree_types":['
                    for i, s in enumerate(tree_list):
                        if i:
                            yield ","
                        yield '"'
                        yield from _short_escaped(s)
                        yield '"'
                    yield '],"twig_types":['
                    for i, s in enumerate(twig_list):
                        if i:
                            yield ","
                        yield '"'
                        yield from _short_escaped(s)
                        yield '"'
                    yield "]}"
                    node = pd_end
                    continue
                stack.append(node)
                node += 1


# --- one object (D-4, D-5, then section 5's steps, then the cluster rules) ----------------


def _carries(tree, blob, wanted):
    """Whether `blob` is a later carrier for C-3 (section 7, revision 3): among its children
    exactly one is named `obj`, and it has no index; that `obj` has exactly one item named
    `InnerDocumentHash`, without an index, a Guid128 that is not an array, equal to `wanted`;
    and exactly one child named `InnerDocument`, without an index. The same name with an
    index is another node or item and breaks "exactly one" (section 4), so it makes the blob
    no carrier. Nothing else about that later object is judged here."""
    data = tree.data
    index_of = tree.index
    obj = None
    for child in iter_children(tree, blob):
        if node_name(tree, child) == b"obj":
            if obj is not None or index_of[child] != -1:
                return False
            obj = child
    if obj is None:
        return False
    hashes = 0
    for name, index, code, pos in iter_items(tree, obj):
        if name == b"InnerDocumentHash":
            hashes += 1
            if hashes > 1 or index != -1 or code != GUID128 or bytes(data[pos:pos + 16]) != wanted:
                return False
    if hashes != 1:
        return False
    inner = 0
    for child in iter_children(tree, obj):
        if node_name(tree, child) == b"InnerDocument":
            inner += 1
            if inner > 1 or index_of[child] != -1:
                return False
    return inner == 1


def _in_scope(frames, wanted):
    """The document of the carrier in scope with this hash, at the object now judged in the
    innermost list (section 7, revision 4), or None. In scope are the carriers before that
    object in its own list and, list by list outwards, the carriers before the object whose
    document the way down goes through. That object itself is not in scope."""
    below = None                          # the document the way down goes through, seen from the list around it
    for frame in reversed(frames):
        target = frame.carriers.get(wanted)
        if target is not None and target is not below:
            return target
        below = frame.doc
    return None


def _live(tree, doc):
    """live(doc), the six counts of canonical-form section 4, for a document that has been
    read completely: documents, objects, nodes, items, elements, bytes."""
    inside = tree.subtree_counts(doc.node)
    live = [1, doc.no, inside[0], inside[1], inside[2], inside[3]]
    if doc.extra is not None:
        for k in range(6):
            live[k] += doc.extra[k]
    return live


def _object(tree, rows, limits, walk, frames, blob, index):
    """Every check of one object. Returns the document it carries, or None."""
    frame = frames[-1]
    doc = frame.doc
    where = doc.path
    data = tree.data

    # D-4
    if tree.n_children[blob] != 1:
        raise _malformed(index, where)
    obj = blob + 1
    if tree.index[obj] != -1 or node_name(tree, obj) != b"obj":
        raise _malformed(index, where)

    # D-5 (and what the cluster rules will need)
    type_pos = instance_pos = None
    type_items = instance_items = 0
    hashes = []
    for name, item_index, code, pos in iter_items(tree, obj):
        if name == b"__ioid":
            type_items += 1
            if item_index == -1 and code == GUID128:
                type_pos = pos
        elif name == b"id":
            instance_items += 1
            if item_index == -1 and code == GUID128:
                instance_pos = pos
        elif name == b"InnerDocumentHash":
            hashes.append((item_index, code, pos))
    if type_items != 1 or instance_items != 1 or type_pos is None or instance_pos is None:
        raise _malformed(index, where)

    slot = doc.base + index
    walk.type_pos[slot] = type_pos
    walk.instance_pos[slot] = instance_pos
    walk.obj_node[slot] = obj
    type_raw = bytes(data[type_pos:type_pos + 16])
    row = rows.get(type_raw)
    if row is not None:
        _examine(tree, blob, obj, row, index, where)                  # steps 1 to 5
        walk.examined[slot] = 1
    else:
        walk.unexamined[type_raw] = walk.unexamined.get(type_raw, 0) + 1

    # Step 6: the cluster rules, for any object
    inner_nodes = [child for child in iter_children(tree, obj)
                   if node_name(tree, child) == b"InnerDocument"]
    if not hashes and not inner_nodes:
        return None
    # C-1
    if len(hashes) != 1 or hashes[0][0] != -1 or hashes[0][1] != GUID128:
        raise _malformed(index, where)
    if len(inner_nodes) > 1 or (inner_nodes and tree.index[inner_nodes[0]] != -1):
        raise _malformed(index, where)
    wanted = bytes(data[hashes[0][2]:hashes[0][2] + 16])
    target = _in_scope(frames, wanted)
    if inner_nodes:
        # C-5, C-4, C-6 for an object that carries its document
        if doc.nesting + 1 > limits.cluster_nesting:
            raise refusal("cluster_nesting_too_deep", limit=limits.cluster_nesting)
        if target is not None:
            raise refusal("shared_reference_ambiguous", index=index, doc=where)
        if 1 > limits.shared_references:
            raise refusal("too_many_shared_references", limit=limits.shared_references)
        inner = _Doc("%s/%d" % (where, index), inner_nodes[0], doc.nesting + 1)
        inner.inner_hash = guid_text(wanted, 0)
        frame.carriers[wanted] = inner
        walk.bound[slot] = 2 * len(walk.docs) + 2      # it is the next document entered
        return inner
    # C-3, C-5, C-6 for an object that is bound
    if target is None:
        # only a later object of its own list is looked at; a list around it never is
        later = frame.blob
        for _ in range(frame.i, doc.no):
            if _carries(tree, later, wanted):
                raise refusal("shared_reference_form_unsupported", index=index, doc=where)
            later = tree.next[later]
        raise refusal("shared_reference_unresolved", index=index, doc=where)
    # the document is used here, at this list's nesting, however shallow it is stored
    if doc.nesting + target.height > limits.cluster_nesting:
        raise refusal("cluster_nesting_too_deep", limit=limits.cluster_nesting)
    if target.references + 1 > limits.shared_references:
        raise refusal("too_many_shared_references", limit=limits.shared_references)
    target.references += 1
    walk.bound[slot] = 2 * target.number + 1
    # the document it is bound to was read completely before this object was reached
    if target.height + 1 > doc.height:
        doc.height = target.height + 1
    live = _live(tree, target)
    if doc.extra is None:
        doc.extra = live
    else:
        extra = doc.extra
        for k in range(6):
            extra[k] += live[k]
    return None


def _walk_documents(tree, table, limits):
    """Phase 8: the stored documents in pre-order, their objects, the unexamined counts."""
    rows = {_raw_guid(type_id): row for type_id, row in table.rows.items()}
    walk = _Walk()
    root = _Doc("", 0, 0)
    if tree.index[0] != -1 or node_name(tree, 0) != b"Document":      # D-1
        raise _malformed(-1, "")
    frames = [_enter(tree, walk, root)]
    nxt = tree.next
    while frames:
        frame = frames[-1]
        if frame.i >= frame.doc.no:
            # The list is done. What it carried is out of scope from here on, so nothing
            # can be bound to those documents any more; this document's own counts go to
            # the document whose object carries it, which is as high as this one and one.
            frames.pop()
            for carried in frame.carriers.values():
                carried.extra = None
            doc = frame.doc
            if not frames:
                walk.root_extra = doc.extra
                break
            parent = frames[-1].doc
            if doc.height + 1 > parent.height:
                parent.height = doc.height + 1
            inside = tree.subtree_counts(doc.node)
            live = _live(tree, doc)
            # its document node leaves the carrier's own part: only what it brings on top stays
            for k in range(4):
                live[k + 2] -= inside[k]
            if parent.extra is None:
                parent.extra = live
            else:
                extra = parent.extra
                for k in range(6):
                    extra[k] += live[k]
            continue
        blob = frame.blob
        index = frame.i
        frame.blob = nxt[blob]
        frame.i = index + 1
        inner = _object(tree, rows, limits, walk, frames, blob, index)
        if inner is not None:
            frames.append(_enter(tree, walk, inner))
    return walk


# --- manifests (section 8) -----------------------------------------------------------------

_PLUGIN_ITEMS = ((b"core", BOOLEAN), (b"id", GUID128), (b"name", STRING), (b"objects", -GUID128),
                 (b"version", VERSION))


def _requirements_ok(tree):
    """Whether `Requirements.root` is laid out as that manifest."""
    data = tree.data
    if tree.index[0] != -1 or node_name(tree, 0) != b"Requirements" or tree.n_items[0] != 1:
        return False
    count = None
    for name, index, code, pos in iter_items(tree, 0):
        if name != b"count" or index != -1 or code != INTEGER32:
            return False
        count = read_int32(data, pos)
    if count is None or count < 0 or tree.n_children[0] != count:
        return False
    position = 0
    for child in iter_children(tree, 0):
        if (tree.index[child] != position or node_name(tree, child) != b"plugin"
                or tree.n_children[child] != 0 or tree.n_items[child] != 5):
            return False
        position += 1
        for (name, index, code, _pos), (wanted, wanted_code) in zip(iter_items(tree, child), _PLUGIN_ITEMS):
            if name != wanted or index != -1 or code != wanted_code:
                return False
    return True


def _requirement_ids(tree):
    """The plug-in ids of a valid `Requirements.root`, as text, in file order."""
    data = tree.data
    for child in iter_children(tree, 0):
        for name, _index, _code, pos in iter_items(tree, child):
            if name == b"id":
                yield guid_text(data, pos)


def _requirement_pieces(tree):
    """The `requirements` member of a valid `Requirements.root`, as pieces of text."""
    data = tree.data
    yield "["
    first = True
    for child in iter_children(tree, 0):
        at = [pos for _name, _index, _code, pos in iter_items(tree, child)]
        yield '%s{"core":%s,"id":"%s","name":' % (
            "" if first else ",", "true" if data[at[0]] else "false", guid_text(data, at[1]))
        yield from value_pieces(data, at[2], STRING)
        yield ',"objects":['
        first = False
        count = read_int32(data, at[3])
        pos = at[3] + 4
        done = 0
        while done < count:
            m = min(_BATCH, count - done)
            text = ",".join('"%s"' % guid_text(data, pos + 16 * k) for k in range(done, done + m))
            yield text if not done else "," + text
            done += m
        yield '],"version":"%d.%d.%d.%d"}' % tuple(read_int32(data, at[4] + 4 * k) for k in range(4))
    yield "]"


_PLUGIN_LINE = re.compile(
    rb"(STANDARD|[0-9A-Fa-f]{8})"
    rb"(-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12})"
    rb" +\(([0-9]+(?:\.[0-9]+){0,3})\) +\"([^\"]+)\" *"
)
_BLANK_LINE = re.compile(rb" *")


class _NotAManifest(Exception):
    pass


def _is_utf8(data):
    """Whether the bytes are UTF-8, found out a piece at a time: nothing as long as the
    entry is built to find it out."""
    decoder = codecs.getincrementaldecoder("utf-8")()
    try:
        for pos in range(0, len(data), _CHUNK):
            decoder.decode(data[pos:pos + _CHUNK])
        decoder.decode(b"", True)
    except UnicodeDecodeError:
        return False
    return True


def _plugin_lines(data):
    """The plug-in lines of a `Plugins.txt` that is UTF-8: (id, id as written, where the
    name begins and ends, where the version begins and ends). A line is matched where it
    lies; neither it nor its name, which may be as long as the entry, is copied.
    Raises _NotAManifest at the first line that is not a plug-in line."""
    pos = 0
    n = len(data)
    while pos < n:
        end = data.find(b"\n", pos)
        if end < 0:
            stop = after = n
        else:
            after = end + 1
            # one carriage return directly before the line feed belongs to the line end
            stop = end - 1 if end > pos and data[end - 1] == 0x0D else end
        if data.find(b"\r", pos, stop) >= 0:
            raise _NotAManifest()              # a carriage return anywhere else, or at the very end
        if _BLANK_LINE.fullmatch(data, pos, stop) is None:
            match = _PLUGIN_LINE.fullmatch(data, pos, stop)
            if match is None:
                raise _NotAManifest()
            token = bytes(match.group(1))
            rest = bytes(match.group(2))
            head = b"00000000" if token == b"STANDARD" else token.lower()
            yield ((head + rest.lower()).decode("ascii"), (token + rest).decode("ascii"),
                   match.start(4), match.end(4), match.start(3), match.end(3))
        pos = after


def _plugin_pieces(data):
    """The `plugins_txt` member of a valid `Plugins.txt`, as pieces of text."""
    jstr = _canon.jstr
    lead = "[{"
    for ident, written, name_at, name_end, version_at, version_end in _plugin_lines(data):
        head = '%s"id":"%s","id_text":%s,"name":' % (lead, ident, jstr(written))
        lead = ",{"
        if name_end - name_at <= _SHORT and version_end - version_at <= _SHORT:
            yield '%s%s,"version":%s}' % (head, stored_text(data, name_at, name_end - name_at),
                                         stored_text(data, version_at, version_end - version_at))
        else:
            yield head
            yield from text_pieces(data, name_at, name_end - name_at)
            yield ',"version":'
            yield from text_pieces(data, version_at, version_end - version_at)
            yield "}"
    yield "[]" if lead == "[{" else "]"


def _batched(pieces):
    """Pieces of text joined into pieces of some `_CHUNK` characters, as UTF-8."""
    batch = []
    size = 0
    for piece in pieces:
        batch.append(piece)
        size += len(piece)
        if size >= _CHUNK:
            yield "".join(batch).encode("utf-8")
            batch = []
            size = 0
    if batch:
        yield "".join(batch).encode("utf-8")


# --- the whole of phases 8 to 10 --------------------------------------------------------------


class Result:
    __slots__ = ("tree", "walk", "requirements_tree", "plugins_data", "agree", "stored", "expanded")


def inspect_archive(archive, trees, totals, table, limits):
    """Phases 8, 9 and 10 on an archive whose node entries passed phase 7."""
    document_tree = requirements_tree = plugins_data = None
    stored_bytes = 0
    for entry in archive.entries:
        if entry.kind == "node":
            stored_bytes += entry.usize
            if entry.name == _archive.DOCUMENT:
                document_tree = trees[entry.index]
            else:
                requirements_tree = trees[entry.index]
        elif entry.name == _archive.PLUGINS:
            plugins_data = entry.data

    # Phase 8
    walk = _walk_documents(document_tree, table, limits)
    docs = walk.docs

    # Phase 9: Requirements.root, then Plugins.txt
    if requirements_tree is not None and not _requirements_ok(requirements_tree):
        raise refusal("manifest_malformed", entry="Requirements.root")
    agree = None
    if plugins_data is not None:
        if not _is_utf8(plugins_data):
            raise refusal("manifest_malformed", entry="Plugins.txt")
        try:
            if requirements_tree is None:
                for _line in _plugin_lines(plugins_data):
                    pass
            else:
                # the two sets of plug-in ids, without holding the lines: every id of
                # Plugins.txt is one of Requirements.root's, and each of those is met
                wanted = dict.fromkeys(
                    (_raw_guid(ident) for ident in _requirement_ids(requirements_tree)), False)
                met = 0
                agree = True
                for line in _plugin_lines(plugins_data):
                    raw = _raw_guid(line[0])
                    seen = wanted.get(raw)
                    if seen is None:
                        agree = False
                    elif not seen:
                        wanted[raw] = True
                        met += 1
                if met != len(wanted):
                    agree = False
        except _NotAManifest:
            raise refusal("manifest_malformed", entry="Plugins.txt") from None

    # Phase 10: total work, then the expanded counts
    if totals.nodes + totals.items + totals.elements > limits.total_work:
        raise refusal("work_limit_exceeded", limit_name="total_work", limit=limits.total_work)
    stored = {"bytes": stored_bytes, "documents": len(docs), "elements": totals.elements,
              "items": totals.items, "nodes": totals.nodes, "objects": len(walk.examined)}

    # live(D) = own(D) + the sum of live(I) over every object of D bound to a stored document I,
    # own(D) being D's document node without the document nodes its objects carry. The walk
    # added live(I) to D at each such object, in whatever list I is carried: a document is
    # read completely before anything can be bound to it. The root's own part is everything
    # in all node entries; the document nodes its objects carry were taken out as they closed.
    # Order of the six counts: documents, objects, nodes, items, elements, bytes.
    total = [1, docs[0].no, totals.nodes, totals.items, totals.elements, stored_bytes]
    if walk.root_extra is not None:
        for k in range(6):
            total[k] += walk.root_extra[k]
    for name, value in (("expanded_documents", total[0]), ("expanded_objects", total[1]),
                        ("expanded_bytes", total[5])):
        limit = getattr(limits, name)
        if value > limit:
            raise refusal("work_limit_exceeded", limit_name=name, limit=limit)
    expanded = {"bytes": total[5], "documents": total[0], "elements": total[4],
                "items": total[3], "nodes": total[2], "objects": total[1]}

    result = Result()
    result.tree = document_tree
    result.walk = walk
    result.requirements_tree = requirements_tree
    result.plugins_data = plugins_data
    result.agree = agree
    result.stored = stored
    result.expanded = expanded
    return result


# --- the result's bytes (canonical-form section 4) ----------------------------------------------


def result_pieces(result, archive, file_sha256, table, limits):
    """The inspection result as pieces of canonical JSON bytes, members in sorted order."""
    jstr = _canon.jstr
    tree = result.tree
    data = tree.data
    walk = result.walk
    docs = walk.docs
    type_pos = walk.type_pos
    instance_pos = walk.instance_pos
    examined = walk.examined
    bound_to = walk.bound

    entries = [{"kind": entry.kind, "name": entry.name.decode("ascii"), "sha256": entry.sha256,
                "uncompressed": entry.usize} for entry in archive.entries]
    head = {"entries": entries, "format_version": _archive.SUPPORTED_FORMAT, "sha256": file_sha256,
            "size": archive.size, "version_entry_hex": archive.version.hex()}
    yield ('{"archive":%s,"declared":[' % _canon.text(head)).encode("utf-8")

    # declared: one per object of an examined type, in the order of `objects`
    def declared():
        rows = table.rows
        obj_node = walk.obj_node
        first = True
        for doc in docs:
            base = doc.base
            for index in range(doc.no):
                slot = base + index
                if not examined[slot]:
                    continue
                if not first:
                    yield ","
                first = False
                row = rows[guid_text(data, type_pos[slot])]
                yield from _declared_pieces(tree, doc, index, obj_node[slot], row)

    yield from _batched(declared())

    yield b'],"documents":['
    batch = []
    for position, doc in enumerate(docs):
        batch.append('%s{"doc":%s,"objects":%d,"references":%d}' % (
            "," if position else "", jstr(doc.path), doc.no, doc.references))
        if len(batch) >= _BATCH:
            yield "".join(batch).encode("utf-8")
            batch = []
    if batch:
        yield "".join(batch).encode("utf-8")
    yield ('],"limits_revision":%s,"manifests":{' % jstr(limits.revision)).encode("utf-8")

    # manifests
    has_requirements = result.requirements_tree is not None
    has_plugins = result.plugins_data is not None
    both = has_requirements and has_plugins
    agree = "null" if result.agree is None else ("true" if result.agree else "false")
    yield ('"agree":%s,"both_present":%s,"plugins_txt":' % (agree, "true" if both else "false")).encode("utf-8")
    if has_plugins:
        yield from _batched(_plugin_pieces(result.plugins_data))
    else:
        yield b"null"
    yield b',"requirements":'
    if has_requirements:
        yield from _batched(_requirement_pieces(result.requirements_tree))
    else:
        yield b"null"
    yield b'},"objects":['

    # objects: grouped by document in the order of `documents`, by index within a document
    batch = []
    first = True
    for doc in docs:
        doc_text = jstr(doc.path)
        base = doc.base
        for index in range(doc.no):
            slot = base + index
            bound = bound_to[slot]
            if not bound:
                inner = "null"
            else:
                inner = '{"doc":%s,"stored":%s}' % (
                    jstr(docs[(bound - 1) >> 1].path), "false" if bound & 1 else "true")
            batch.append('%s{"doc":%s,"examined":%s,"index":%d,"inner":%s,"instance_id":"%s","type_id":"%s"}' % (
                "" if first else ",", doc_text, "true" if examined[slot] else "false", index, inner,
                guid_text(data, instance_pos[slot]), guid_text(data, type_pos[slot])))
            first = False
            if len(batch) >= _BATCH:
                yield "".join(batch).encode("utf-8")
                batch = []
    if batch:
        yield "".join(batch).encode("utf-8")

    yield b'],"persistent_data":['
    yield from _batched(_persistent_data_pieces(tree, docs, walk, jstr))

    yield ('],"schema":%s,"table_revision":%s,"unexamined":[' % (
        jstr(SCHEMA), jstr(table.revision))).encode("utf-8")

    def unexamined():
        lead = '{"count":'
        for type_id, count in sorted((guid_text(raw, 0), count) for raw, count in walk.unexamined.items()):
            yield '%s%d,"type_id":"%s"}' % (lead, count, type_id)
            lead = ',{"count":'

    yield from _batched(unexamined())
    yield ('],"work":%s}' % _canon.text({"expanded": result.expanded, "stored": result.stored})).encode("utf-8")
