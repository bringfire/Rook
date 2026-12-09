"""The two programmatic entry points (contract/cli.md).

Both return the canonical JSON as bytes or raise ``Refusal``. The limits and
the table are validated first (``ValueError`` when they are not valid files);
a source that cannot be opened raises ``OSError`` before any reading begins.
The source's bytes are taken once, at most ``archive_bytes`` + 1 of them, and
a file is closed before anything is judged.

The output is produced in pieces and counted as it is produced: one that
would be longer than ``result_bytes`` is refused when the count passes the
limit, so no more than the limit (and the piece that passed it) is ever held.
"""

from . import _archive, _canon, _nodes
from ._limits import Limits
from ._refusal import refusal
from ._table import Table


def _read_trees(archive, limits):
    """Phase 7: every node entry in directory order. Returns (trees by entry index, totals)."""
    totals = _nodes.Totals()
    trees = {}
    for entry in archive.entries:
        if entry.kind == "node":
            trees[entry.index] = _nodes.parse_tree(entry.data, limits, totals)
    return trees, totals


def _bounded(pieces, limits):
    """The pieces joined, or the refusal of an output longer than `result_bytes`."""
    limit = limits.result_bytes
    held = []
    size = 0
    for piece in pieces:
        size += len(piece)
        if size > limit:
            raise refusal("work_limit_exceeded", limit_name="result_bytes", limit=limit)
        held.append(piece)
    return b"".join(held)


def _tree_pieces(archive, trees):
    yield b'{"entries":['
    first = True
    for entry in archive.entries:
        name = _canon.jstr(entry.name.decode("ascii"))
        lead = "" if first else ","
        first = False
        if entry.kind == "node":
            yield ('%s{"kind":"node","name":%s,"node":' % (lead, name)).encode("utf-8")
            for piece in _nodes.node_chunks(trees[entry.index]):
                yield piece.encode("utf-8")
            yield b"}"
        else:
            yield ('%s{"kind":"%s","length":%d,"name":%s,"sha256":"%s"}' % (
                lead, entry.kind, entry.usize, name, entry.sha256)).encode("utf-8")
    yield b"]}"


def tree(source, limits):
    """The tree form of a ``.ghz`` file (phases 1 to 7, then the output limit), as canonical JSON bytes."""
    limits = limits if isinstance(limits, Limits) else Limits(limits)
    src = _archive.Source(source, limits.archive_bytes)
    try:
        archive = _archive.read_archive(src, limits, (_archive.DOCUMENT, _archive.REQUIREMENTS))
    finally:
        src.close()
    trees, _totals = _read_trees(archive, limits)
    return _bounded(_tree_pieces(archive, trees), limits)


def inspect(source, table, limits):
    """The inspection result of a ``.ghz`` file (every phase), as canonical JSON bytes."""
    from . import _inspect

    limits = limits if isinstance(limits, Limits) else Limits(limits)
    table = table if isinstance(table, Table) else Table(table)
    src = _archive.Source(source, limits.archive_bytes)
    try:
        archive = _archive.read_archive(
            src, limits, (_archive.DOCUMENT, _archive.REQUIREMENTS, _archive.PLUGINS))
        # of exactly the bytes that were just read; they are let go before the trees are built
        file_sha256 = src.sha256()
    finally:
        src.close()
    trees, totals = _read_trees(archive, limits)
    result = _inspect.inspect_archive(archive, trees, totals, table, limits)
    # the last check of all: the length of this very output
    return _bounded(_inspect.result_pieces(result, archive, file_sha256, table, limits), limits)


def extract_topology(source, table, limits):
    """Extract canonical ``rook.gh2.topology/1`` JSON bytes from a valid ``.ghz`` file without Rhino."""
    from . import _inspect, _topology

    limits = limits if isinstance(limits, Limits) else Limits(limits)
    table = table if isinstance(table, Table) else Table(table)
    src = _archive.Source(source, limits.archive_bytes)
    try:
        archive = _archive.read_archive(
            src, limits, (_archive.DOCUMENT, _archive.REQUIREMENTS, _archive.PLUGINS))
        file_sha256 = src.sha256()
    finally:
        src.close()
    trees, totals = _read_trees(archive, limits)
    result = _inspect.inspect_archive(archive, trees, totals, table, limits)
    return _bounded(_topology.topology_pieces(result, archive, file_sha256), limits)
