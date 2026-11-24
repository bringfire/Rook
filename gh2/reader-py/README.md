# rook_gh2_reader (R2)

A reader for Grasshopper 2 `.ghz` files, written from the frozen bundle
(`format-description.md` and `contract/`, bundle v5: description and canonical form at
revision 4, table and refusal codes at revision 3, limits at revision 2) and nothing else. Python standard library only,
Python 3.10 or later. It opens nothing but the files it is given, runs nothing, and gives a
complete canonical result or a refusal, never a partial result.

```python
import rook_gh2_reader

rook_gh2_reader.inspect(source, table, limits) -> bytes   # every phase
rook_gh2_reader.tree(source, limits) -> bytes             # phases 1 to 7
rook_gh2_reader.Refusal                                   # .code, .cause
```

`source` is the archive's bytes or a path. `table` and `limits` are the parsed JSON of an
examined-types table and a limits file. For any input bytes the only exception is `Refusal`;
a source that cannot be opened raises `OSError` before reading begins, and a table or limits
value that is not a valid file raises `ValueError` before the source is looked at.

```
python -m rook_gh2_reader inspect <file> --table <table.json> --limits <limits.json>
python -m rook_gh2_reader tree    <file> --limits <limits.json>
```

Exit 0: read, the canonical JSON on stdout. Exit 3: refused, the refusal on stdout. Exit 2: the
command could not run, one line on stderr. The arguments are accepted in this order only. Run it
with this folder as the working directory or on `PYTHONPATH`.

The output of either command is at most `result_bytes` long: it is counted as it is produced,
a longer one is refused with `work_limit_exceeded`, and nothing of it is printed.

**One reading.** The file's bytes are taken once, at most `archive_bytes` + 1 of them, and the
file is closed before anything is judged; `archive.sha256` and `archive.size` are of those bytes.

**Bounded.** Nothing whose size the input controls beyond its stored bytes is held. A stored text
is escaped as bytes, a slice at a time, wherever it goes: into the digest of a long array, into
the tree form, into `declared` and the manifests of a result. The archive's bytes are let go once
its entries are expanded. `tests/scale_probe.py` measures it.

## Layout

| Module | What it does |
|---|---|
| `_archive.py` | Phases 1 to 6: size, end record and directory (read by this code, no `zipfile`), directory records, the `version` entry, bounded expansion with `zlib`, entry names |
| `_nodes.py` | Phase 7: the node tree with every check of section 3.6 in order; a compact pre-order index instead of objects; the tree form of values |
| `_inspect.py` | Phases 8 to 10: documents and objects, examined types, clusters, manifests, work; the inspection result |
| `_table.py`, `_limits.py` | Validation of the two contract files |
| `_canon.py` | Canonical JSON |
| `_refusal.py` | `Refusal` and the closed list of codes with their cause templates |
| `__main__.py` | The command line |

Nothing recurses on the depth of a tree or on the nesting of clusters. Memory is kept to the
entries' bytes plus a few integers a node and an object: items, and what an examined object
declares, are read again from the validated bytes when they are needed, and the output is
produced in pieces so that no more than `result_bytes` of it is ever held.

## Tests

```
python -m pytest gh2\reader-py\tests -q
```

With `ROOK_GH2_FIXTURES` set to the bundle's folder every test runs: the development fixtures,
negatives and boundary cases byte for byte, the canonical vectors, truncations and byte changes.
Without it the tests that need the bundle are skipped with that reason and the rest run on
archives the tests build themselves (`tests/helpers.py`).

`tests/scale_probe.py` is a manual probe, not a test: it runs the command line on archives at
the default limits and on hostile ones and prints time, peak memory and output size. On Windows
each command runs in a job that may commit 268,435,456 bytes, as the acceptance worker's does,
and the figure is the job's own peak. A file given by its path is probed as it is.
