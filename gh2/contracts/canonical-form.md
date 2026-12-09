# Canonical form of a reader's output

Revision 5. (Revision 5 introduces `rook.gh2.inspection/2` for Step 3.5: adds `user_name`, `fallback_name`, and `cluster_boundary` to `listen`/`shout`, adds the `emap_shader` kind, adds the top-level `persistent_data` summary across all objects, and states the `shared_reference_unresolved` wording by scope. Revision 4 restored an escape in §1 and bounded `{field}` in §5.) Two readers given the same file, table and limits must print **the same bytes**. This file fixes every
choice two implementers would otherwise make differently. Literal vectors are in `canonical-vectors.json`.

## 1. Serialisation

The output is one JSON value serialised by the rules of RFC 8785 (JSON Canonicalization Scheme), restricted to what a
result can hold:

- UTF-8, no byte-order mark, no whitespace between tokens, no trailing newline.
- Object members are sorted by name, comparing names as sequences of **UTF-16 code units** (not code points, not UTF-8
  bytes, not by culture). Member names are unique.
- A string is written between `"` with exactly these escapes: `\"`, `\\`, `\b`, `\t`, `\n`, `\f`, `\r`, and `\u00xx`
  (lower-case hexadecimal) for every other character below U+0020. Every other character is written as itself in
  UTF-8 — including `/`, U+007F and everything above it.
- A number is an integer written in decimal without sign for zero or positive values, with `-` for negative ones, no
  leading zeros, no fraction, no exponent. **A result never holds a non-integer number.**
- `true`, `false`, `null`.

## 2. Numbers and strings: which is which

| Quantity | JSON |
|---|---|
| A stored Integer32, a Byte, an index, a slot number | number |
| A size, length or count the reader computes (bytes, objects, nodes, items, elements, references) | number; the limits keep every one below 2^53 |
| A stored 64-bit integer (a DateTime64) | **string** of its signed decimal value |
| Float32, Float64, Decimal96, Complex128 | **string**: the lower-case hexadecimal of the stored bytes, in file order (8, 16, 32, 32 characters) |
| Guid128 | string: lower-case, hyphenated 8-4-4-4-12; the first three groups are the stored little-endian fields |
| Version | string: the four stored Int32 in decimal, joined by `.` |
| A hash | string: lower-case hexadecimal SHA-256 |
| Boolean | `true` / `false` |
| String | string |

## 3. The tree form (`tree`)

```
{"entries": [ e, … ]}                                  in the order of the zip directory
e = {"kind":"node","name":"Document.root","node": n}
  | {"kind":"text"|"other","name":"…","length": <bytes>,"sha256":"…"}      of the uncompressed bytes
n = {"index": <Int32, -1 for none>,"items":[ i, … ],"name":"…","nodes":[ n, … ]}       items and nodes in file order
i = {"array": true|false,"index": <Int32, -1 for none>,"name":"…","type":"<type name>","value": v}
```

Type names: `Boolean`, `Byte`, `Integer32`, `DateTime64`, `Guid128`, `Float32`, `Float64`, `Decimal96`, `Complex128`,
`Version`, `String`, `FilePath`.

`v` for a single value is as §2. For a `FilePath`:

```
{"absolute": form|null, "relative": form|null}      form = {"extension":"…","file":"…","folders":["…", …]}
```

`v` for an array:

- of `Byte`: always `{"length": <count>, "sha256": "<of the stored bytes>"}` — whatever the count, 0 included;
- of any other type, with 64 elements or fewer: a JSON array of the elements' values, in stored order;
- of any other type, with 65 elements or more: `{"count": <count>, "sha256": "…"}`, the hash taken over the UTF-8 bytes
  of the elements' canonical JSON texts joined by one line feed (U+000A), with none after the last. A text can be six
  times its stored bytes (U+0001 is written `\u0001`, six bytes for one): feed the hash as the texts are produced and do not hold them —
  an array within the limits must not make a reader pass the memory acceptance runs it under (`cli.md`).

This digest rule is for stored value arrays only. `entries`, `items`, `nodes` and every array of the inspection result
are always listed in full.

## 4. The inspection result (`inspect`)

Every successful result has exactly these members.

```
{"archive": A, "declared": [ d, … ], "documents": [ D, … ], "limits_revision": "…", "manifests": M,
 "objects": [ o, … ], "persistent_data": [ p_d, … ], "schema": "rook.gh2.inspection/2", "table_revision": "…", "unexamined": [ u, … ], "work": W}
```

- `table_revision`, `limits_revision`: the `revision` strings of the table and limits files given.
- **A** = `{"entries":[{"kind","name","sha256","uncompressed"}, …], "format_version": 2, "sha256": "<of the whole
  file: of exactly the bytes this result was read from, `cli.md`>", "size": <bytes of the whole file>, "version_entry_hex": "<50 characters>"}`. `entries` is in directory order
  and includes `version`; `kind` is `node`, `text` or `other` as the format description assigns it; `sha256` and
  `uncompressed` are of the entry's uncompressed bytes.
- **D** = `{"doc": "<path>", "objects": <its No>, "references": <objects bound to it>}`. One per **stored** document, in
  pre-order: the root (`doc` `""`, `references` 1), then for each object of a document, by index, that carries an inner
  document, that document followed by its own. `doc` of an inner document is its carrier's `doc` + `/` + the carrier's
  index: `"/4"`, `"/7/0"`.
- **o** = `{"doc", "examined": true|false, "index", "inner": null | {"doc": "<path of the stored document it is bound
  to>", "stored": true|false}, "instance_id", "type_id"}`. Every stored object of every stored document, grouped by
  document in the order of `documents`, by `index` within a document. `inner` is not null exactly when the object has
  `InnerDocumentHash`; `stored` is true for the object that carries the document.
- **d** — one per object of an examined type, in the order of `objects`:
  `{"doc", "index", "kind", "type_id"}` plus the members of its kind (all always present):

  | `kind` | Further members |
  |---|---|
  | `listen` | `"active_slot"`: the stored `DependencyIndex`; `"cluster_boundary"`: the stored `ClusterBoundary` Integer32 or `null`; `"fallback_name"`: the stored `FallbackName` string or `null`; `"slots"`: `[{"absolute": form\|null, "relative": form\|null, "slot": k}, …]`, one per stored `Dependency[k]`, by `k` (0 to 3 in every file seen; the index is reported as stored); `"user_name"`: the stored `UserName` string or `null` |
  | `shout` | `"cluster_boundary"`: the stored `ClusterBoundary` Integer32 or `null`; `"fallback_name"`: the stored `FallbackName` string or `null`; `"stream_backup"`, `"stream_data"`: the stored Boolean or `null` when the key is absent; `"stream_path"`: the stored string or `null`; `"user_name"`: the stored `UserName` string or `null` |
  | `data_to_file` | `"file_path"`: string or `null`; `"overwrite"`: Boolean or `null` |
  | `data_from_file` | `"active_slot"`: the stored `ActiveSlot` or `null`; `"slots"`: `[{"path": "…", "slot": 0–2}, …]` for the stored `SlotA` (0), `SlotB` (1), `SlotC` (2), in that order |
  | `image` | `"image_uri"`: string or `null` |
  | `cluster` | none |
  | `emap_shader` | `"environment_map"`: the stored `EnvironmentMap` String on `obj`, or `null` when absent |

  A string here is the stored text, unchanged: no separator is normalised, nothing is resolved.
- **p_d** — `{"doc", "index", "path", "tree_types": [ "…", … ], "twig_types": [ "…", … ]}` — one per `PersistentData` descendant node below `obj` (for **every** object, examined or unexamined, skipping any `InnerDocument` subtree), in the order of `objects` and pre-order within an object. `path` starts at `obj/` with segments `<name>` (un-indexed) or `<name>[<index>]` (indexed). `tree_types` holds the distinct non-array `String` values of item `τ` directly on that `PersistentData` node; `twig_types` holds the distinct non-array `String` values of item `τ` on any descendant node strictly below that `PersistentData` node. Both arrays are deduplicated and sorted by UTF-16 code units (§1). Once inside a `PersistentData` node, nested `PersistentData` nodes are not emitted separately.
- **u** = `{"count": <stored objects of that type, in all stored documents>, "type_id": "…"}`, one per type id that is not
  in the table, sorted by `type_id` (as text; all are lower-case).
- **M** = `{"agree": null|true|false, "both_present": true|false, "plugins_txt": null | [ p, … ], "requirements": null |
  [ r, … ]}`.
  `r` = `{"core": true|false, "id": "<guid>", "name": "…", "objects": [ "<guid>", … ], "version": "a.b.c.d"}` in file
  order; `objects` is always listed in full here (it is an array of the result, not a tree value).
  `p` = `{"id": "<guid, with STANDARD read as 00000000, lower-case>", "id_text": "<the token as written>", "name": "…",
  "version": "<as written between the brackets>"}` in line order.
  `both_present` is true when both forms are in the archive; `agree` is `null` unless both are, and then true exactly
  when the set of `id` in `requirements` equals the set of `id` in `plugins_txt`.
- **W** = `{"expanded": c, "stored": c}`, `c` = `{"bytes", "documents", "elements", "items", "nodes", "objects"}`.
  - `stored`: `documents` = the length of `documents`; `objects` = the length of `objects`; `nodes`, `items`,
    `elements` = the nodes, items and elements of **all node entries** (elements are array elements and the folders of
    every form of every stored path); `bytes` = the sum of the node entries'
    uncompressed sizes. `total_work` (limits) is `nodes + items + elements`.
  - `expanded`: the format's own count of what following every reference goes through. It is a counting model, not
    a measure of what GH2 allocates when it opens the file (that was not measured). Define for a stored document its **own part**: everything in its document node
    except the `InnerDocument` nodes below it (for the root: everything in all node entries except the `InnerDocument`
    nodes). Then `live(D) = own(D) + Σ live(I)` over **every object of D that is bound to a stored inner document I**,
    carrier or not. `expanded` is `live(root)`, computed separately for each of the six counts, where `own` counts 1
    document, `No` objects, and the nodes, items, elements and encoded bytes of the own part (a node's bytes run from
    its marker to the end of its last child). The limits `expanded_documents`, `expanded_objects`, `expanded_bytes` are
    checked, in that order and after `total_work`, with arithmetic that stops as soon as a limit is passed; nothing is
    built from a reference to compute them. Last of all comes `result_bytes`: the length in bytes of this very output;
    a result longer than the limit is refused (`work_limit_exceeded`, `{limit_name}` `result_bytes`) and nothing of it
    is printed. The same limit bounds the output of `tree`. It bounds a result and a tree form only: a refusal is
    printed whatever `result_bytes` is.

## 5. A refusal

`{"refused":{"cause":"…","code":"…"}}` — serialised by §1. `code` is one of `refusal-codes.json`; `cause` is that
code's template with its parameters filled: a number in decimal, a name taken from the file, the table or the limits.
Only `{field}` holds text from the file (as the whole `{field}` parameter text, whatever its source), and at most 512 bytes of it (the format description's §5), so a refusal is
short whatever the file holds.
Never a path of the machine, never a platform's message. Acceptance compares the code between readers and checks each
cause against its template; a parameter named `offset` is not compared.

## 6. What decides ties

- Order of checks: the format description is the authority (§1, §3.6, §5, §7 and §8 there); `refusal-codes.json`
  gives each code's phase, and the phases come in their numbered order.
- Order of arrays: stated at each array above. Nothing in a result is ordered by a hash table's iteration order.
- Text comparison: byte for byte, except object-member sorting (§1) and entry-name duplicates (ASCII lower-case).
