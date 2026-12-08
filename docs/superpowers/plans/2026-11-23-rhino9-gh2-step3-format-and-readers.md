# Rhino 9 + Grasshopper 2 — Step 3 (Format Description, Examined-Types Table, Readers R1 and R2) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Rook reads a Grasshopper 2 `.ghz` file without Rhino and without running anything, within enforced limits, in C# and in Python, and both readers give the same inspection result for the same bytes, table and limits — shown by the acceptance tests of the design's section 5.4, not assumed.

**Architecture:** One written format description, each rule tied to a witness file, plus one contract fixed down to literal bytes (result, canonical form, refusal codes and their order, limits, examined-types table). Two readers are written from that bundle alone by two separate fresh sessions that never see each other's code. Expected results are built by separate code from McNeel's reading library and the archive itself; a reserve of files that neither the description's author nor the readers' authors have used is opened only at acceptance. Only forms a witness shows are supported; everything else has a disposition fixed before any reader runs.

**Tech Stack:** C# / .NET 8 class library with no package or Rhino reference (R1), xunit 2.9 for its tests; Python standard library only (R2), pytest; RFC 8785 canonical JSON; the step 1a tools (`oracle.exe`, `zipsurvey.py`, the probe harness) on a developer machine; a Windows job object for the bounded worker.

**Spec:** `C:\UDEV\Rook\docs\superpowers\specs\2026-11-22-rhino9-gh2-foundation-design.md` (revision 3): sections 5.2, 5.3, 5.4, 5.5 (TR-1 to TR-6), 5.10 (PL-1 to PL-7), 7 (steps 3 and 3s), 10. Inputs from step 1a: `artifacts\rhino9-gh2\step1a\report\step1a-report.md` and the files it indexes. Reviews this plan answers: `artifacts\rhino9-gh2\review\astra-round8-review.md` (the results) and `astra-round9-review.md` (R9-01 to R9-13, on the first draft of this plan).

## Global Constraints

- **GC-1. Who reads what (the design's PL-3, as carried out).**
  - The **format description** is written by a session that has already seen the layout; it says so in its first paragraph. **Byte-layout rules are established from the files' raw bytes and controlled variation only.** The oracle's dumps — what McNeel's library reports about a file through its public interface — may be read to corroborate what a value means, and the provenance statement says so. Not opened: `artifacts\rhino9-gh2\research\`, the research parser, the API graph, or anything derived from the API graph (`static-storage.*.json`, the `census` blocks of `examined-types-table.v0.json`).
  - **R1 and R2 are written by two separate fresh sessions**, each given the frozen bundle of Task 9 and nothing else. Neither sees the other reader, the research material, the API graph, the oracle's source, the step 1a probe code, or any file outside the bundle.
  - The session that wrote the description never writes or patches reader code. A failure at acceptance is first classified (Task 13 Step 8): an implementation bug goes back to that implementation's session; only a rule the witnesses show to be wrong or missing changes the description.
  - Every bundle handed over is frozen and recorded with a SHA-256 of its file list and contents.
- **GC-2. Placement and the release boundary.** Everything this step adds to the repository goes under one new top-level folder, `gh2\`, which neither the Python wheel (`packages = ["src/rook"]`) nor the installer (`mcp_server\src\rook\*`) nor `Rook.sln` picks up. **Nothing here ships by being merged.** Wiring a reader into Rook's runtime is a later step and a separate decision. **Staying local and git-ignored** under `artifacts\rhino9-gh2\step3\`: the format description and every fixture and negative file. **Publication** — a merge to `main` included — of the readers, the contract, the table and any test data waits for the owner's decision on the licence question (design PL-6, O-3); this plan ends on a branch.
- **GC-3. Dispositions are fixed before any reader runs.** Every file in the corpus has one expected disposition in `corpus.json`: `read`, or `refuse` with a code, or `unsupported` with a code. A refusal of a file marked `read` fails acceptance. A form with no positive witness is `unsupported`: the five value types seen in none of 343 files (UInteger32, Integer64, UInteger64, BigInteger, Serializable → `value_type_unsupported`), a stored path form or shared-reference arrangement no file shows. The readers do not guess an encoding. (This is narrower than the design's layer 2, which reads the serialisable type as an opaque length and hash: with no file showing how such a value is framed, even skipping it would be a guess.)
- **GC-4. No dependencies in the readers.** R1's library: `net8.0`, no `PackageReference`, no reference to Rhino, Grasshopper or `GrasshopperIO`. R2: Python standard library only, `requires-python >= 3.10`. Test projects may use xunit and pytest.
- **GC-5. A complete result or a refusal.** Never a partial result. From R1's entry point no exception escapes for any input bytes; from R2's only `Refusal` is raised. Codes come from the closed list; which code wins when a file breaks several rules is fixed by the validation order (Task 6); causes are fixed templates, never a platform's exception text.
- **GC-6. The result is a function of the bytes, the table and the limits.** Nothing in it depends on the file's path, the machine, the time, or dictionary order. Strings are never normalised.
- **GC-7. McNeel's library never ships and is never copied.** `oracle.exe` loads it from the Rhino 9 install on the developer machine, on known-good files only. No negative file is ever given to GH2.
- **GC-8. Git.** Branch `feat/gh2-reader`, created from `main` explicitly (`git worktree add <path> -b feat/gh2-reader main`), in its own worktree. Commits on that branch only once the owner has said commits may be made; no `Co-Authored-By` line. No push, no pull request, no merge without the owner's explicit approval. `main` and Rook on Rhino 8 are not touched.
- **GC-9. Evidence.** A proof includes an observation the code under test did not produce; every test is shown able to fail. A claim says no more than its observation: a value received shows whose content contributed, not which file was opened or when.
- **GC-10. Clean checkout and the acceptance record.** The tests that need no local fixture (canonical form, refusal order on archives the test builds itself, limits arithmetic, containment, prediction) run and pass on a clean checkout. Tests that need local files are **skipped by name with the reason** when `ROOK_GH2_FIXTURES` is not set. The readers count as accepted only for a revision that has an `acceptance.json` naming that commit and that bundle hash; a missing script or a skipped run is "not accepted", never green.
- **GC-11. Scope.** `structure` (ports, wires, groups) is step 3s. Admission, the bridge, the index and the GraphRoots prototype are steps 4a to 4c. Requirement A-3 is not changed here: the readers report facts, including `unexamined`. The design's X-2 is claimed only for the quantities Task 7 bounds.

## Review Focus

- **RF-1. Every checker inherits one mistake.** The description, the table, the expected results and the canonical form are each one author's work. Expected: complete held-out results are compared with expectations built without the description; a reserve the authors never used; literal byte vectors from outside (published RFC 8785 examples, hand-derived stored-byte cases). Pinned in Tasks 2, 5, 8 and 13.
- **RF-2. A file passes that then costs GH2 far more than Rook counted.** Expected: expanded documents, objects, nodes, elements and **bytes** are counted transitively with checked arithmetic before anything is built; the worker's memory, time and output are enforced, not recorded. Pinned in Tasks 7 and 13 (T-4).
- **RF-3. A row is called closed on thin evidence, or leaving a row out hides a document.** Expected: a row needs a per-field witness at its exact path, children included; and a cluster's inner document is traversed and counted whether or not the `Cluster` row is closed. Pinned in Tasks 3 and 4.
- **RF-4. Two conforming readers return different bytes or different refusals.** Expected: literal expected bytes for every representation choice; a fixed validation order with multi-fault files. Pinned in Tasks 5, 6 and 13.
- **RF-5. A reader session read more than its bundle; or a reader bug is absorbed into the description.** Expected: each session reports every path it opened; each acceptance failure is classified against the witnesses before anything changes. Pinned in Tasks 11, 12 and 13.

---

## File Structure

In the repository (worktree of `feat/gh2-reader`), all under `gh2\`:

| Path | Responsibility |
|---|---|
| `gh2\README.md` | What this folder is; that nothing in it is wired into Rook or shipped yet |
| `gh2\contracts\inspection-result.schema.json` | JSON Schema of the inspection result and of a refusal |
| `gh2\contracts\canonical-form.md`, `canonical-vectors.json` | Representation rules and literal byte vectors |
| `gh2\contracts\refusal-codes.json` | The closed list: code, cause template, phase in the validation order |
| `gh2\contracts\limits.json` | Operational ceilings, with the corpus headroom behind each |
| `gh2\contracts\examined-types-table.json` | Examined types for one GH2 build |
| `gh2\contracts\cli.md` | The command-line contract |
| `gh2\contracts\containment-cases.json`, `prediction-cases.json` | Shared cases for Tasks 10 and 14 |
| `gh2\reader-cs\Rook.Gh2.Reader\` | R1 (library) |
| `gh2\reader-cs\Rook.Gh2.Reader.Cli\` | Console host for R1, for tests and cross-comparison |
| `gh2\reader-cs\Rook.Gh2.Reader.Tests\` | xunit tests of R1 |
| `gh2\reader-py\rook_gh2_reader\` | R2 (package); `python -m rook_gh2_reader` is its command line |
| `gh2\reader-py\tests\` | pytest tests of R2 |
| `gh2\support-cs\Rook.Gh2.Support\`, `gh2\support-py\rook_gh2_support\` | Containment (TR-3) and provider prediction, with their tests. Not reader code |
| `gh2\acceptance\` | The cross-reader acceptance tests and `bounded_run.ps1` |

Local, git-ignored (`C:\UDEV\Rook\artifacts\rhino9-gh2\step3\`):

| Path | Responsibility |
|---|---|
| `corpus\corpus.v1.json` | Every file by path and SHA-256, its family, its set, and its expected disposition |
| `description\format-description.md` | The format description with its rule table |
| `tools\` | `corpus.py`, `hexpair.py`, `table_v1.py`, `negatives.py`, `expected.py`, `accept.py`, `mutate_reader.py` |
| `negatives\`, `boundary\` | Files that must be refused; files at and just under a limit that must be read |
| `expected\` | The expected inspection result for each file marked `read` |
| `bundle\v<n>\`, `bundle\v<n>.sha256` | What a reader session receives |
| `out\`, `report\`, `progress.md` | Run outputs; `step3-report.md`; the executor's ledger |

### The contract in brief (fixed here; Tasks 5 to 7 write it out with literal bytes)

**Command line**, identical for both readers (`<reader>` is `Rook.Gh2.Reader.Cli.exe` or `python -m rook_gh2_reader`):

```
<reader> inspect <file> --table <examined-types-table.json> --limits <limits.json>
<reader> tree    <file> --limits <limits.json>
```

Exit 0 with the canonical JSON on stdout (UTF-8, no byte-order mark, no trailing newline). Exit 3 with `{"refused":{"code":"…","cause":"…"}}` — the file was read and refused. Exit 2 with nothing on stdout and one line on stderr — the command could not run: wrong arguments, the file cannot be opened, the table or limits file is not valid. Nothing else on stdout.

**Programmatic entry points:**
- R1: `namespace Rook.Gh2.Reader; public static class GhzReader { public static InspectionOutcome Inspect(System.IO.Stream archive, ExaminedTypesTable table, Limits limits); }`. The stream is read from its current position to its end, need not be seekable, and is not disposed; at most `archive_bytes + 1` bytes are taken from it. `InspectionOutcome` holds either `CanonicalJson` (UTF-8 bytes) or `Refusal { Code, Cause }`.
- R2: `rook_gh2_reader.inspect(source: bytes | os.PathLike, table: dict, limits: dict) -> bytes`, or raises `rook_gh2_reader.Refusal(code, cause)`.

**Inspection result** — every successful result has all of these keys:

```json
{"schema": "rook.gh2.inspection/1", "table_revision": "…", "limits_revision": "…",
 "archive": {"size": 0, "sha256": "…", "format_version": 2, "version_entry_hex": "…",
             "entries": [{"name": "Document.root", "kind": "node", "uncompressed": 0, "sha256": "…"}]},
 "documents": [{"doc": "", "objects": 3, "references": 1}],
 "objects": [{"doc": "", "index": 0, "instance_id": "…", "type_id": "…", "examined": true, "inner": null}],
 "declared": [{"doc": "", "index": 0, "type_id": "…", "kind": "listen"}],
 "unexamined": [{"type_id": "…", "count": 2}],
 "manifests": {"requirements": null, "plugins_txt": null, "both_present": false, "agree": null},
 "work": {"stored": {"documents": 1, "objects": 3, "nodes": 0, "items": 0, "elements": 0, "bytes": 0},
          "expanded": {"documents": 1, "objects": 3, "nodes": 0, "items": 0, "elements": 0, "bytes": 0}}}
```

Decisions that two implementers would otherwise make differently:

- **Order.** `archive.entries` is in the order of the zip's central directory. `documents` is pre-order: the root, then for each object in file order that **stores** an inner document, that document and, recursively, its own. `objects` and `declared` are grouped by document in the order of `documents`, and by `index` within a document.
- **`doc` and `index`.** `index` is the stored index of the object in its document's object list; the list must run 0, 1, 2 … in file order, or the file is refused (`object_malformed`). `doc` is `""` for the root and otherwise the path of stored indices of the clusters that store the documents on the way down: `"/4"`, `"/4/0"`.
- **Shared inner documents.** A stored inner document appears once in `documents`, with `references` the number of cluster objects bound to it (1 or more). Every cluster object has `inner: {"doc": "<path of the stored document it is bound to>", "stored": true|false}` — `stored` true for the one that carries the document; every other object has `inner: null`.
- **Counts.** `unexamined[].count` and `work.stored` count what is stored. `work.expanded` counts what GH2 would build: each reference counts its document again, transitively through nesting.
- **Slots.** A `listen`'s `slots` lists only slots present in the file, each `{"slot": 0-3, "absolute": form|null, "relative": form|null}` with `form = {"folders": [...], "file": "…", "extension": "…"}`. `active_slot` is −1 to 3.
- **Manifests.** `requirements` and `plugins_txt` each carry what that form declares, in file order, or null when absent. `agree` is null unless both are present; then it is true exactly when the two sets of plug-in ids are equal. Versions, names and object lists are reported and not compared.
- **Tree form** (`tree`): `{"entries": [e, …]}` in central-directory order, where `e` is `{"name", "kind": "node", "node": n}` or `{"name", "kind": "text"|"other", "length", "sha256"}`, and `n = {"name", "index", "items": [{"name", "index", "type", "array", "value"}], "nodes": [n]}`. `oracle.exe` gains a `--canonical` mode that prints the same form.
- **Values.** JSON numbers only for quantities that fit 32 bits and for sizes and counts below 2^53. A stored 64-bit integer (a date-time's ticks included) is a decimal string. A GUID is a lower-case hyphenated string. A version is its stored components joined by dots. Float32, Float64, Decimal96 and Complex128 are the lower-case hexadecimal of their stored bytes in file order. A byte array is always `{"length", "sha256"}`. Any other array of GH2 values is listed in full up to 64 elements; from 65 it is `{"count", "sha256"}`, the hash taken over the UTF-8 of its elements' canonical JSON joined by one line feed with none at the end. This digest rule applies to GH2 value arrays only — never to `objects`, `declared` or any other array of the result.

**Refusal codes** (closed list; Task 6 fixes each one's cause template and phase): `archive_too_large`, `not_a_zip`, `zip_directory_too_large`, `too_many_entries`, `zip_unsupported_feature`, `entry_name_unsafe`, `entry_name_duplicate`, `version_entry_missing`, `version_entry_malformed`, `format_version_unsupported`, `entry_too_large`, `archive_expands_too_much`, `zip_integrity_failure`, `node_entry_unlisted`, `document_entry_missing`, `tree_truncated`, `tree_trailing_bytes`, `tree_too_deep`, `tree_too_many_nodes`, `tree_too_many_items`, `string_too_long`, `string_not_utf8`, `array_too_long`, `count_out_of_range`, `duplicate_name_index`, `value_type_unsupported`, `tree_malformed`, `object_malformed`, `stored_path_form_unsupported`, `examined_field_unexpected`, `examined_field_missing`, `examined_field_wrong_type`, `cluster_nesting_too_deep`, `shared_reference_unresolved`, `shared_reference_ambiguous`, `shared_reference_form_unsupported`, `too_many_shared_references`, `manifest_malformed`, `work_limit_exceeded`.

---

### Task 1: Witnesses still to be made (Rhino 9)

**Files:** Create `artifacts\rhino9-gh2\step1a\probes\p08_variation.py`, `p01_bindings.py`; extend `step1a\lib\gh2api.py` with `report_deep`.

**Interfaces — produces:**
- `report_deep(doc) -> dict`: recursive — for every document, every object's instance id, type id, user name and exposed settings; for a `Listen` all four slots and the active slot; for a cluster, the identity of its inner document and that document reported the same way. Keyed by instance id so that a setting cannot be attributed to the wrong object.
- New fixtures under `step1a\fixtures\gen\<build>\` and pairs under `fixtures\pairs\<build>\`, each with its record, the record now holding `report_deep` of the reopened file.

- [ ] **Step 1: `report_deep`, test first.** On step 1a's `cluster-listen-file` fixture it must return the inner `Listen` with its path under the cluster's instance id; on `listen-active-fileb` all four slots. Run before writing it: fail. Write it; run: pass. Re-record the existing generated fixtures with it (new record files beside the old ones; the files themselves are not rewritten).
- [ ] **Step 2: The six types' settings.** For `Listen`, `Shout`, "Data To File", "Data From File", the image sampler and `Cluster`: list every setting each exposes (properties with a setter, methods that set a slot) by reflection on the live type, **and the same for each type's parameters and attributes object**. Vary each alone from one base file as a four-save pair (`a`, `a2`, `b`, `b2`); every enumeration value; for text an empty, an ASCII and a non-ASCII value. Then the combinations a setting's meaning depends on: streaming with and without backup; each "Data From File" slot with each active slot; a `Listen` with a file slot and each boundary flag.
- [ ] **Step 3: Path forms.** A consumer on `C:` with its provider on `D:` (a scratch folder there, removed afterwards) — GH2 cannot write a relative form across drives, so this may be the witness for a stored absolute-only path; a provider several folders up; several down; a UNC-style and a `\\?\` path if the interface accepts them. What is stored is recorded either way.
- [ ] **Step 4: The bindings fixture.** One file with two **distinguishable** inner documents (different object counts and names), a third cluster bound to the first of them again, and a cluster nested in a cluster; each inner `Listen` with a different slot filled. Its record carries `report_deep`. Then write, **by hand and without the table or the description**, `bindings.expected.json`: which cluster is bound to which stored document, and which slot belongs to which object, from what was built.
- [ ] **Step 5: `multi.ghz`** (made in step 1a without a record) gets its record.
- [ ] **Step 6: Run the oracle** over everything new (`tools\dump_all.ps1`).

### Task 2: The corpus, its families, and the reserve

**Files:** Create `step3\tools\corpus.py`, `step3\corpus\corpus.v1.json`, `step3\report\maxima.json`, `step3\progress.md`.

**Interfaces — produces:** `corpus.v1.json` = `{"gh2_build", "fixed_utc", "files": [{"id", "path", "sha256", "source": "generated|pair|census|shipped|negative|boundary", "family", "set": "dev|heldout|reserve", "expected": null}]}` (`expected` is filled in Task 8). `maxima.json` = the largest value seen for each quantity a limit bounds, **including the expanded counts and `total_work` as Task 7 defines them**.

- [ ] **Step 1: List every file** with its SHA-256: generated fixtures, pairs, census files, shipped examples (by their path in the Rhino 9 install; read in place, never copied).
- [ ] **Step 2: Assign families.** A family is everything made together: a fixture's folder; all four saves of one pair; a provider with its consumers; all census files of one assembly. A family is never split across sets.
- [ ] **Step 3: Set the reserve aside first** — before Task 3 or Task 4 opens anything: every family whose name's SHA-256 starts below `0x20` (about an eighth), and every shipped example whose file hash starts below `0x40` (about a quarter). **The reserve is not opened by the author of the table or of the description**; its expectations are built in Task 8 from McNeel's library and GH2's own report only. `corpus.py --guard` lists the reserve's paths so that a tool run by the author can refuse them.
- [ ] **Step 4: Split the rest by family:** family-name hash below `0x70` → held out from the reader sessions; the rest is the development set. All shipped examples not in the reserve are held out. Write the counts per set and per source.
- [ ] **Step 5: Measure the maxima** over everything except the reserve.
- [ ] **Step 5a: A census of zip features in valid files** (all sets; container facts only): for every archive, each record's general-purpose flags, compression method, version needed, extra-field ids, whether a data descriptor or a zip64 field or locator is present, and whether a comment is. **Whatever occurs in a file GH2 wrote is supported**: Task 6's `zip_unsupported_feature` covers only features that occur in none of them. The entry-count headroom is read off here too (`declared_entries` is 64; the report says how far the corpus is from it).
- [ ] **Step 6: Check.** `corpus.py --verify` re-hashes every file and fails on any difference (see it fail on a list altered by one character); no family appears in two sets (see it fail with one file moved).

### Task 3: The examined-types table

**Files:** Create `step3\tools\table_v1.py`, `gh2\contracts\examined-types-table.json`, `step3\report\table-account.md`.

**Interfaces — produces:** `examined-types-table.json` = `{"revision", "gh2_build", "types": [{"type_id", "type_name", "kind", "effect_class", "fields": [{"path", "name", "channel": "store|keyed-bag|child", "value_type", "presence": "always|optional", "witness"}], "children": [{"path", "multiplicity", "fields": [...]}], "locations": [{"field", "direction", "form", "derived"}], "variation"}]}`. `kind` is the contract's `declared[].kind`; `effect_class` is the design's F-6 class (1 to 4), kept apart from it. `table_v1.py` is written new: it takes fields from fixture, pair and shipped dumps only — **nothing from step 1a's `table_v0.py`, its census blocks or the API graph**, and nothing from the reserve.

A row may be called closed only with this account, written per type in `table-account.md`:

1. **Every allowed field at its exact path** — the object's own items, its keyed-bag keys, and the items and keyed-bag keys of each child it stores (parameters, pins, attributes) — each with a witness file that shows it, and whether it is always or sometimes present. A key seen only on another type, or at another path, is not allowed here.
2. **Children and multiplicity:** which child nodes occur, how many, and whether their number varies.
3. **Conditional settings:** every setting whose stored form depends on another, with the pair that shows each state.
4. **Effects:** what is read, what is written, what place is derived (from step 1a's records: the `Shout` backup folder), each with its record.
5. **What reading does:** whether GH2's reopening changes or renames anything stored (compare the file with a save of the reopened document).

- [ ] **Step 1: Build the candidate field lists** for the six types with `table_v1.py`.
- [ ] **Step 2: Write the account for each type.** Where any of the five points cannot be completed, **the type is left out of the table** and the report says which point failed.
- [ ] **Step 3: Check each kept row against the corpus (reserve excluded):** every instance has only allowed fields at allowed paths and every `always` field. An instance that does not is a finding: the row gains the field with that witness, or the type leaves the table.
- [ ] **Step 4: State what the table does not decide.** Whether or not `Cluster` is in the table, its inner documents are traversed and counted: nesting and shared references are rules of the **format description** (Task 4), not of a row. A cluster whose type is not in the table is reported as unexamined **and** its inner document still appears in `documents`, `objects` and `work`.

### Task 4: The format description

**Files:** Create `step3\tools\hexpair.py`, `step3\description\format-description.md`.

**Interfaces — produces:** `hexpair.py <a.ghz> <b.ghz> --entry <name>` → the uncompressed bytes of that entry in both files side by side in hexadecimal, differing runs marked with their offsets; it refuses a path in the reserve. `format-description.md` with: the provenance statement; the archive; the `version` entry; the node tree (node header, names and indices, item header, each supported value type, arrays, child nodes, end of entry); documents and objects; the keyed bag; clusters, nesting and shared inner documents; both manifest forms; the unsupported forms; and the **rule table** `rule id | rule | witness file(s) | the variation that shows it | witness class (generated / shipped)`.

- [ ] **Step 1: The provenance statement first** (design PL-1, PL-3): that the layout was seen before, in McNeel's compiled reading library, during research on 2026-11-21 and 22; that this is used only as a guess to test; that byte-layout rules here rest on raw bytes and controlled variation; that McNeel's library's public output was read to corroborate meanings; what was not opened (GC-1).
- [ ] **Step 2: Test `hexpair.py`** on step 1a's `vt-int32` pair: one run of differing bytes in `Document.root`, none in `Requirements.root`. Alter one more byte in a copy: two runs. Give it a reserve path: refused.
- [ ] **Step 3: Derive each rule from bytes.** For every rule: state it; name the witness and the one thing that varies; confirm it on at least one other file. Order: archive → `version` entry → node and item framing → value types (Boolean, Integer32, Float64, String at the same and a different length and with non-ASCII text, Guid128, DateTime64, the path type; Byte, Float32, Decimal96, Complex128, Version and the array forms from the files that hold them) → objects and their stored indices → keyed bag → clusters → manifests.
- [ ] **Step 4: The `version` entry.** State what the witnesses show (25 bytes in every file; the first four bytes; which bytes differ between unchanged saves) and no more. Bytes with no rule are carried in the result as hexadecimal.
- [ ] **Step 5: Format version 1.** Examine the one witness, the shipped `Group.ghz` (not in the reserve — if the split put it there, it is exchanged for the next file by hash and the exchange recorded): does every rule hold on it unchanged? Version 1 is then supported **for the forms that file shows and no others**; otherwise it is `format_version_unsupported`. Decided here, before any reader exists.
- [ ] **Step 6: Clusters and shared inner documents** — the witnessed arrangements only, from step 1a's fixtures and Task 1's bindings fixture. Everything else is unsupported, unresolved or ambiguous, each with its code.
- [ ] **Step 7: The unsupported list**, each entry with what was sought, why no witness exists, and its code. A stored absolute-only path is on it only if Task 1 Step 3 did not obtain one.
- [ ] **Step 8: Read the description against three files it was not derived from** (one generated, one pair, one shipped; none from the reserve): every byte of `Document.root` is accounted for by a rule. A byte no rule covers is a missing rule.

### Task 5: Canonical form, with literal bytes

**Files:** Create `gh2\contracts\canonical-form.md`, `canonical-vectors.json`, `inspection-result.schema.json`, `cli.md`; modify `artifacts\rhino9-gh2\step1a\tools\oracle\Program.cs` (add `dump --canonical`).

**Interfaces — produces:** `canonical-vectors.json` = `[{"id", "input", "canonical_utf8_hex", "source"}]`, where `source` says where the expected bytes come from.

- [ ] **Step 1: Write out every decision of "The contract in brief"** with one worked example each, as literal bytes.
- [ ] **Step 2: Vectors that do not share the readers' convention:**
  - the examples published in RFC 8785 itself, copied with their expected output — among them the key-sorting example, and one added key from a supplementary plane whose UTF-16 order differs from its code-point order (expected bytes worked out by hand from the RFC's rule and shown);
  - hand-derived stored-value cases: for one Float64, one Float32, one Decimal96, one Complex128, one GUID, one version and one date-time, the bytes copied from a named offset of a named fixture (by `hexpair.py`) beside the JSON they must become;
  - the array boundary: 64 elements listed, 65 as a digest, with the digest worked by hand for a five-element toy and by `sha256sum` for the 65;
  - a byte array of 65 bytes (binary rule, not the digest rule);
  - a result whose `objects` array has 100 entries (never a digest).
- [ ] **Step 3: A check that the vectors are self-consistent** without any reader: `python -I canon_check.py` recomputes each `canonical_utf8_hex` where the standard library can, and is seen to fail on a vector altered by one character.
- [ ] **Step 4: `oracle.exe dump --canonical`, test first** (`selftest.ps1 -Only o`): the same file twice gives identical bytes; values follow the rules above; entries are in central-directory order.

### Task 6: Refusals — codes, order, causes

**Files:** Create `gh2\contracts\refusal-codes.json`.

**Interfaces — produces:** `refusal-codes.json` = `{"revision", "phases": [...], "codes": [{"code", "phase", "cause_template", "parameters"}]}`. A cause is its template with the named parameters filled with decimal numbers or with names taken from the file — never a path, never a platform's message.

The validation order — **the first check that fails, in this order, is the refusal**:

1. **Size:** `archive_too_large`.
2. **End record and directory**, read by the reader's own code before any zip library is used: `not_a_zip`, `zip_directory_too_large`, `too_many_entries`.
3. **Directory records, in directory order:** `zip_unsupported_feature` (encryption; a compression method other than stored or deflate; zip64; a multi-disk archive — **less anything Task 2 Step 5a found in a valid file**, which is then a supported feature with its own rule in the description), then `entry_name_unsafe` (absolute, or containing `..`), then `entry_name_duplicate` (exact, or equal ignoring case, or equal after treating `\` as `/`).
4. **The `version` entry:** `version_entry_missing`, `version_entry_malformed`, `format_version_unsupported`.
5. **Expansion, entry by entry in directory order**, counting as bytes are produced: `entry_too_large`, `archive_expands_too_much`, `zip_integrity_failure` (CRC or size not as declared).
6. **Entry names:** `node_entry_unlisted`, `document_entry_missing`.
7. **Each node entry in directory order, in byte order.** At any point a count is checked first against its limit (`array_too_long`, `string_too_long`, `tree_too_many_nodes`, `tree_too_many_items`, `tree_too_deep`), then against the bytes that remain (`count_out_of_range`); `tree_truncated` only when a fixed-size field runs past the end; then `string_not_utf8`, `value_type_unsupported`, `duplicate_name_index`, `tree_malformed`; `tree_trailing_bytes` at the end of the entry.
8. **Objects, documents in pre-order, objects by index:** `object_malformed`, `stored_path_form_unsupported`, `examined_field_wrong_type`, `examined_field_unexpected`, `examined_field_missing`, then `cluster_nesting_too_deep`, `shared_reference_form_unsupported`, `shared_reference_unresolved`, `shared_reference_ambiguous`, `too_many_shared_references`.
9. **Manifests:** `manifest_malformed`.
10. **Work:** `work_limit_exceeded`, checked as the counts accumulate and before anything is expanded.

- [ ] **Step 1: Write the file** with a template for each code.
- [ ] **Step 2: Multi-fault cases for Task 8's negatives**, each with the code the order gives: a duplicate entry name in an archive that also lacks `Document.root`; an array count above its limit in an entry that is also truncated; an unsafe name and an unsupported compression method on the same record; an unlisted field in an object whose document also holds an unresolved reference.

### Task 7: Limits and the bounded worker

**Files:** Create `gh2\contracts\limits.json`, `gh2\acceptance\bounded_run.ps1`.

**Interfaces — produces:**
- `limits.json` = `{"revision", "limits": {"<name>": {"value", "corpus_maximum", "headroom"}}}`. The values are **operational ceilings chosen for what Rook should accept, not multiples of the examples**:

| Limit | Value | Limit | Value |
|---|---|---|---|
| `archive_bytes` | 67,108,864 | `string_bytes` | 4,194,304 |
| `declared_entries`, `actual_entries` | 64 | `array_elements` | 4,000,000 |
| `directory_bytes` | 65,536 | `cluster_nesting` | 16 |
| `entry_uncompressed_bytes` | 67,108,864 | `shared_references` (per stored document) | 256 |
| `total_uncompressed_bytes` | 134,217,728 | `expanded_documents` | 1,024 |
| `node_depth` | 64 | `expanded_objects` | 200,000 |
| `total_nodes` | 1,000,000 | `expanded_bytes` | 268,435,456 |
| `total_items` | 4,000,000 | `total_work` | 16,000,000 |

- **What is counted.** `total_work` = nodes + items + array elements, stored. The expanded counts take every reference to a shared inner document as that whole document again — its objects, nodes, items, elements **and bytes** — transitively through nested clusters, with arithmetic that refuses on overflow, **before** anything is built from a reference. Exceeding any expanded limit is `work_limit_exceeded`, with the limit named in the cause.
- `bounded_run.ps1 -Command <exe and arguments> -MemoryBytes <n> -Seconds <n> -OutputBytes <n>` runs a reader as a child in a Windows job object with a hard memory ceiling, ends it at the time limit, cuts its output at the byte limit, and reports `{exit_code, ended_by: "exit|memory|time|output", peak_bytes, seconds, output_bytes}`.

- [ ] **Step 1: Write `limits.json`,** filling `corpus_maximum` and `headroom` from Task 2's `maxima.json`. A limit with less than tenfold headroom over the corpus is named in the report as tight.
- [ ] **Step 2: `bounded_run.ps1`, test first:** a child that allocates past the ceiling is ended with `memory`; one that sleeps past the limit with `time`; one that prints without end with `output`; a well-behaved one returns its exit code. Run before writing: fail. Write; run: pass.
- [ ] **Step 3: Test limit files** for Task 8: one small `limits.json` per limit that lowers **only that limit**, so that a file can cross one boundary without crossing another.

### Task 8: Dispositions, negatives, and expected results

**Files:** Create `step3\tools\negatives.py`, `step3\tools\expected.py`, `step3\negatives\`, `step3\boundary\`, `step3\expected\`; modify `corpus.v1.json`.

**Interfaces — produces:**
- Every file in `corpus.v1.json` gains `expected`: `{"disposition": "read"}`, or `{"disposition": "refuse", "code", "limits": "<which limits file>"}`, or `{"disposition": "unsupported", "code"}`. **Fixed here, before any reader exists.**
- `negatives\<id>\{file.ghz, made.json}` — must be refused. `boundary\<id>\{file.ghz, made.json}` — at or just under a limit, must be read. `made.json` = `{"id", "rule_broken" | "limit", "expected", "built_from", "how"}`.
- `expected.py <archive> --tree <oracle canonical tree> --table … --limits … → <expected inspection result>`: takes **the archive itself** as well as McNeel's reading — the size and hash, the zip members in directory order with their sizes and hashes, the raw `version` entry, the text of `Plugins.txt` — and builds the whole expected result by its own code. It never reads the description.

- [ ] **Step 1: Negatives, archive level:** each code of phases 1 to 6 at least once (the cases of the first draft: wrong magic; an end record declaring too many entries; an oversize directory; duplicate names exact, by case, by separator; absolute and climbing names; no `version` entry, 24 and 26 bytes, format version 3; an entry `Other.root`; no `Document.root`; an entry that expands past its limit; a total that does; a CRC that does not match; an encrypted flag; a small archive with one huge entry the reader has no use for).
- [ ] **Step 2: Negatives, tree and object level:** truncation inside a node header, a name, an item value and an array; trailing bytes; one level too deep; a count above the bytes that remain; a negative count; invalid UTF-8 in a name and in a value; duplicate item and duplicate child; each of the five unsupported type codes and an unknown one; an examined type with an unlisted field **at the object and inside a child**, with an `always` field missing, with a field of the wrong type; a hash matching no stored document; two different documents under one hash; a hash-only reference before its document; nesting and references one past their limits; a file within every stored limit whose expanded bytes pass `expanded_bytes` only through references.
- [ ] **Step 3: Boundary files** (`read`): for each limit, with that limit's own limits file, a file **exactly at** the limit and one just under; the negative just over is in Step 1 or 2.
- [ ] **Step 4: The multi-fault files** of Task 6 Step 2.
- [ ] **Step 5: Manifest files** (`read`): both forms agreeing; both disagreeing; **two archives with identical node entries and different `Plugins.txt` text** — their expected results must differ.
- [ ] **Step 6: Unsupported forms from the corpus** get `unsupported` with their code; version 1 as Task 4 Step 5 decided.
- [ ] **Step 7: Check with McNeel's library what must be readable:** every boundary and manifest file is read by `oracle.exe`. No negative is given to GH2.
- [ ] **Step 8: Generate `expected\`** for every file marked `read`, the reserve included (the author runs the tool over the reserve without opening its output). Check on the development set: `declared` agrees with what GH2 reported on reopening (the `report_deep` records, design T-2), and the bindings fixture's expected result agrees with the hand-written `bindings.expected.json`. A difference is a defect in `expected.py` or the table, or a finding — settled before going on.

### Task 9: Freeze the bundle

**Files:** Create `step3\bundle\v1\`, `step3\bundle\v1.sha256`.

**Interfaces — produces:** `bundle\v1\` holds `format-description.md`; `contract\` (a copy of `gh2\contracts\`, vectors included); `fixtures\dev\` with each file's reader-neutral facts (`<file>.facts.json`: size, hash, zip members in order); `expected\dev\`; `negatives\` and `boundary\` **for the development families only**, with `made.json` and the limits file each needs; `README.md`. It holds no oracle program or dump, no probe code, no held-out or reserve file, no shipped example.

- [ ] **Step 1: Assemble; list every file with its SHA-256** into `v1.sha256` (sorted paths; the hash of that list is the bundle's revision). At least one negative of each phase is kept **out** of the bundle for acceptance.
- [ ] **Step 2: Check what is not there:** no path contains `oracle`, `research`, `api-graph`, `heldout` or `reserve`; no file's hash equals a shipped example's, a held-out file's or a reserve file's.

### Task 10: Provider prediction (before acceptance needs it)

**Files:** Create `gh2\contracts\prediction-cases.json`, `gh2\support-py\rook_gh2_support\resolve.py`, `gh2\support-cs\Rook.Gh2.Support\ProviderPrediction.cs`, tests beside each.

**Interfaces — produces:**
- Python: `predict_provider(slot: dict, context: dict, exists: Callable[[str], bool]) -> dict` returning `{"candidate": str | None, "basis": "relative" | "absolute" | "none" | "unknown", "witness": str}`. `context` is `{"kind": "file", "directory": "…"}`, `{"kind": "inner-document"}` or `{"kind": "no-path"}`.
- C#: `public static Prediction ProviderPrediction.Predict(ListenSlot slot, PredictionContext context, Func<string, bool> exists)` with `record StoredPath(string[] Folders, string File, string Extension)`, `record ListenSlot(StoredPath? Absolute, StoredPath? Relative)`, `record Prediction(string? Candidate, string Basis, string Witness)`.
- The rule goes **no further than step 1a's records**: for a top-level file — the relative form joined to the directory if that file exists, else the absolute form if it exists, else none; for an inner document or a pathless document with an absolute form that exists — that form (`absolute`); for either with a relative form only — `unknown` (one fixture received nothing; that does not make it a rule). The result is a candidate under a stated existence snapshot, for a consumer solved fresh; an open consumer was seen to keep its earlier value.

- [ ] **Step 1: `prediction-cases.json` from step 1a's records**, each case naming its record and binding each marker value to the fixture path that published it: both forms existing and differing; only one; neither; consumer moved; a decoy at the relative place; relative-only at top level; two-form inside a cluster; relative-only inside a cluster (`unknown`); two-form in a pathless document (from `p07 ctor-dependencies`); relative-only in a pathless document (`unknown`).
- [ ] **Step 2: Tests first in both languages; run: fail. Implement; run: pass.**
- [ ] **Step 3: Say the limit in both docstrings:** corroborated by whose content a consumer received; not a record of which file GH2 opened.

### Task 11: R1 — the C# reader (a fresh session)

**Files:** Create `gh2\reader-cs\Rook.Gh2.Reader\`, `Rook.Gh2.Reader.Cli\`, `Rook.Gh2.Reader.Tests\`.

**Interfaces:** Consumes `bundle\v1\` and nothing else. Produces the C# entry point and the command line of the contract.

The brief, complete: the absolute path of `bundle\v1\` (it is outside the worktree, under `C:\UDEV\Rook\artifacts\`); the three project folders it may write; GC-3 to GC-6; "read only the bundle folder and the three project folders"; "the library has no package reference; the test project may use xunit"; "work test-first"; "your last message lists every path you opened, every place the description or contract was unclear or silent and what you assumed, and the test command with its result".

- [ ] **Step 1: The session writes its tests first:** every development file gives exactly its expected result; every bundle negative its expected code, cause included; every boundary file is read under its limits file; the canonical vectors; no input makes `GhzReader.Inspect` throw (the negatives, and each development file truncated at every 97th byte).
- [ ] **Step 2: It implements R1** in the phases of the validation order, with one place for the limits and one for the codes.
- [ ] **Step 3: `dotnet test gh2\reader-cs\Rook.Gh2.Reader.Tests -c Release`** passes with `ROOK_GH2_FIXTURES` set to the bundle, and without it passes the fixture-free tests and names the rest as skipped.
- [ ] **Step 4: The executor checks the session's report** (RF-5): every path opened is inside the bundle or the three folders; the library's project file has no `PackageReference`; each assumption listed is answered in writing.

### Task 12: R2 — the Python reader (another fresh session)

**Files:** Create `gh2\reader-py\rook_gh2_reader\`, `gh2\reader-py\tests\`.

**Interfaces:** Consumes `bundle\v1\` and nothing else — in particular not `gh2\reader-cs\`. Produces `rook_gh2_reader.inspect`, `Refusal`, and `python -m rook_gh2_reader`.

The brief is Task 11's with the paths changed and one line added: "do not open `gh2\reader-cs\`".

- [ ] **Step 1: Tests first**, the same groups as Task 11 Step 1, in pytest.
- [ ] **Step 2: It implements R2** with the standard library only; `zipfile` may be used only after the reader's own code has checked the end record and the directory against the limits.
- [ ] **Step 3: `python -m pytest gh2\reader-py\tests -q`** passes with `ROOK_GH2_FIXTURES` set, and without it passes the fixture-free tests and shows the rest skipped with the reason.
- [ ] **Step 4: The executor checks the session's report** as in Task 11 Step 4, and that importing the package pulls in nothing outside the standard library (`python -X importtime -c "import rook_gh2_reader"`).

### Task 13: Acceptance (design T-1 to T-6)

**Files:** Create `step3\tools\accept.py`, `step3\tools\mutate_reader.py`, `gh2\acceptance\test_cross_reader.py`, `step3\report\acceptance.json`.

**Interfaces:** Consumes both command lines through `bounded_run.ps1`, `oracle.exe`, `expected\`, `negatives\`, `boundary\`, `corpus.v1.json`. Produces `acceptance.json` = `{"commit", "bundle_revision", "corpus_revision", "rows": [{"test", "file", "set", "result": "pass|fail", "detail"}]}`.

- [ ] **T-1 — the same bytes, and the right ones.** For every file marked `read`, held-out and reserve included: `inspect` and `tree` from R1 and R2 are byte-identical; **and each reader's whole `inspect` output equals `expected\`, byte for byte**. *Shown able to fail:* one byte altered in R2's output; one manifest line altered in an expected file.
- [ ] **T-2 — against GH2's own report.** For every generated fixture, `declared` equals what `report_deep` recorded on reopening, object by object by instance id. Where what was set differs from what was reopened, the reopened value is the expectation and the case is listed.
- [ ] **T-3 — against McNeel's library, GH2's live view, and the hand-written bindings.** (a) `tree` from both readers equals `oracle.exe dump --canonical`, as bytes. (b) Per object, by instance id: type id, and for examined types every slot, name and setting, equal `report_deep`. (c) The bindings fixture: which cluster is bound to which stored document and which slot belongs to which object equal `bindings.expected.json`. (d) For step 1a's provider and consumer fixtures, `predict_provider`'s candidate is the provider whose value the consumer received — content corroboration, not a file open. Comparisons that cannot be made (a field `report_deep` does not expose) are listed, not passed over.
- [ ] **T-4 — limits, enforced.** Every boundary file is read and every over-limit file refused with its own code, by both readers, each under that limit's limits file. Every corpus, boundary and negative file is run through `bounded_run.ps1` with 268,435,456 bytes of memory, 20 seconds and 33,554,432 bytes of output: none may be ended by `memory`, `time` or `output`. The expanded-bytes case and the huge-unused-entry case are among them.
- [ ] **T-5 — named defects.** `mutate_reader.py` applies each to a copy of each reader and runs that reader's tests; the named test must fail: a declared field dropped; the last instead of the first of a duplicate accepted; a hash-only reference bound to the wrong document; one limit raised by one; an unlisted field of an examined type skipped; **an unlisted field inside a child skipped; a later check in the validation order answered before an earlier one**. A defect no test catches is a missing test, asked of that reader's session.
- [ ] **T-6 — the corpus run.** With `corpus.v1.json` as fixed: every file's outcome against its disposition — `read` files read, `refuse` and `unsupported` files refused with their code — reported by set and by source. **A file marked `read` that is refused is a failure**, not a statistic. Spot checks against a fresh open in Rhino 9: two files of each of the six kinds, the bindings fixture, a shared-document file, two shipped examples and two census files (object count, type ids, each `Listen`'s paths).
- [ ] **Step 7: The reserve.** Opened now for the first time: T-1 and T-3(a) on it. A failure here that the development and held-out sets did not show is reported as such — it measures what the author's own files could not.
- [ ] **Step 8: Classify every failure before changing anything.** Against the witnesses: does the description state the rule, and does a file show it? If yes and a reader departs from it → **that reader's session fixes its reader**. If the description is wrong or silent → the rule is corrected or added with its witness, the bundle becomes `v2` with a new hash, both sessions are told what changed. If `expected.py` or the table is wrong → fixed, with the witness. The executor edits no reader.
- [ ] **Step 9: Commit** (once the owner has allowed commits): everything under `gh2\`. Record the commit in `acceptance.json` by re-running the acceptance on that commit.

### Task 14: Containment (design TR-3, TR-4)

**Files:** Create `gh2\contracts\containment-cases.json`, `gh2\support-py\rook_gh2_support\containment.py`, `gh2\support-cs\Rook.Gh2.Support\Containment.cs`, tests beside each.

**Interfaces — produces:**
- Python: `is_contained(path: str, root: str) -> dict` with `contained: bool`, `resolved_path`, `resolved_root`, `resolved_ancestor`, `reason`. C#: `public static ContainmentResult Containment.IsContained(string path, string root)` with the same fields.
- Rule (TR-3): for a path that exists, its final path taken from an open handle lies inside the root's final path, segment by segment; for one that does not, the deepest existing ancestor is resolved the same way and the remaining segments appended. A drive-relative path (`C:name`) is **rejected** (`reason: "drive-relative"`), not interpreted.

- [ ] **Step 1: `containment-cases.json`** — each case a tree to build and, **stated separately, the expected `contained`, the expected resolved ancestor and the expected reason**: inside; outside; a sibling whose name starts with the root's; `..` segments; a different case in a segment; a trailing separator; a junction inside pointing out; a junction outside pointing in; a missing leaf under a junction that points out; a dangling junction (its target removed); an ancestor that exists but cannot be opened, as against one that is absent; a root that is itself a junction; `\\?\` forms; a drive-relative path.
- [ ] **Step 2: Tests first in both languages.** Each asserts the boolean, the ancestor and the reason from the case — never merely that two answers differ. The independent answer for a **missing leaf**: the test then creates a harmless sentinel file at that path and looks, by listing the two candidate folders directly, which one received it; that must match the resolved path. For an existing path it also compares with the operating system's final path for a handle on it.
- [ ] **Step 3: Implement both; run: pass.** Then the swap case: resolve, replace a folder on the path with a junction, resolve again; **both expected answers are in the case** and both are asserted.
- [ ] **Step 4: A case-sensitive folder** (`fsutil file setCaseSensitiveInfo`), if the machine allows it. Where it cannot be set the test is skipped by name **and the report lists case-sensitive folders as not covered**.

### Task 15: The owner's hand-saved files (a versioned extension)

**Files:** Create `step3\corpus\corpus.v2.json`, `step3\report\editor-saved.md`.

- [ ] **Step 1: When the six files are in `artifacts\rhino9-gh2\fixtures-hand\`:** they form `corpus.v2.json` = v1 plus these, as `source: hand`, with dispositions fixed before either reader is run on them. The v1 acceptance result is kept as it is.
- [ ] **Step 2: Editor against interface** (step 1a's P-13): the hand-saved file; it opened and saved through the interface; that one opened and saved again — all with the same content flags. What only the editor writes: entries, items, keyed-bag keys, at which paths.
- [ ] **Step 3: Run both readers.** For each refusal: an unlisted field of an examined type (the row gains it with this witness, table revision 2 — or the type leaves the table); a form with no rule (the description gains it, a new bundle); or something that is rightly refused.
- [ ] **Step 4: A second acceptance run** on v2, recorded beside the first. Until the files arrive this task is open and the report says the readers were accepted on interface-saved and shipped files only.

### Task 16: Report, ledger, review

**Files:** Create `step3\report\step3-report.md`, `artifacts\rhino9-gh2\review\astra-round10-prompt.md`; modify `artifacts\rhino9-gh2\claims-ledger.md`.

- [ ] **Step 1: The report:** bundle revisions and hashes; what each session opened; `acceptance.json` by test and by set, the reserve apart; every failure and how it was classified; every assumption a reader session reported and its answer; which types are in the table and which were left out and why; limits with their headroom, the tight ones named; the provenance statement as it stands; what is on the branch and what is local; **what must be decided before anything here is merged or published** (the licence question now covers the readers, the contract, the table and the test vectors); what steps 3s, 4a, 4b and 4c can and cannot rely on.
- [ ] **Step 2: Ledger rows** for what was shown, each with what it does not cover.
- [ ] **Step 3: Astra reads the results**, read-only, in the background. Questions: where the two readers could agree and both be wrong; which limit a crafted file could pass and still cost GH2 more than was counted; which test could not have failed; whether the provenance statement says more than happened. Verify each finding before changing anything.
- [ ] **Step 4: Hand over to the owner:** what is on the branch; the open items; and the decisions asked for.

---

## Calls made in this plan, for the owner to change before it runs

- **CP-1. Who reads what.** The description's author may read McNeel's library's public output to corroborate meanings; byte rules come from the files. The readers are written by two separate fresh sessions from the frozen bundle only.
- **CP-2. Placement.** Everything goes under a new top-level `gh2\` folder that the wheel, the installer and the solution do not pick up, so nothing ships by being merged. The description and all fixture files stay local. Any merge or publication waits for the licence decision.
- **CP-3. The examined set.** Revision 1 of the table tries six types — `Listen`, `Shout`, "Data To File", "Data From File", the image sampler, `Cluster` — and keeps only those whose account is complete. Everything else is reported as unexamined. What admission does with unexamined types is step 4a's.
- **CP-4. Three sets.** Development (seen by all), held out (not seen by the reader sessions), and a reserve that the description's and table's author does not open until acceptance.
- **CP-5. Limits** are operational ceilings (the table in Task 7), not multiples of the examples; the report gives the headroom over the corpus.
- **CP-6. The result carries a `work` section** (stored and expanded counts), which the design does not list among the required sections.
- **CP-7. Containment and provider prediction** are built here because the acceptance table names them; they hold no format knowledge.

## What this plan does not do

- It does not read ports, wires or groups (`structure`, step 3s), build the bridge or the index, or open or solve anything through Rook.
- It does not change requirement A-3 or decide what admission does with unexamined types.
- It does not wire a reader into Rook, add anything to the solution, the installer or a release, or publish, push or merge.
- It does not need the kernel file trace.
