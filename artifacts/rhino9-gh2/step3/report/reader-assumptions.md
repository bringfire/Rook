# What the two reader sessions assumed, and the answer to each

Bundle v1 (revision `a1acf9ad…d106a`). R1 = the C# reader's session (its `gh2\reader-cs\REPORT.md`); R2 = the Python
reader's session (its final message). Neither saw the other. An answer is one of:

- **as meant** — the reading is what the description intended; revision 2 says it in words;
- **rule added** — the description was silent or wrong; revision 2 gains the rule stated here;
- **no rule needed** — it cannot arise with the contract's files, or it is outside the bytes of a `.ghz` file.

Where the two sessions assumed differently, the row says so: those are the places where two honest readers of
revision 1 could give different answers, and each gets a case in bundle v2.

## Assumptions

| # | R1 | R2 | Subject | Answer |
|---|---|---|---|---|
| 1 | U1 | U8 | "A node named X", "exactly one item X": may it carry an index? | **as meant**: none of `Document`, `Objects`, `obj`, `No`, `__ioid`, `id`, `InnerDocumentHash`, `InnerDocument`, `Count`, `Requirements`, `count`, a plug-in's five items carries an index; an indexed namesake breaks "exactly one". Both assumed this. |
| 2 | U2 | U10 | A keyed bag's `Val` with an index outside 0 … Count−1, or with none | **rule added** (K-3): `object_malformed`. Both assumed this. |
| 3 | U3 | — | The sentence listing which stored type goes with which `Typ` | **as meant**: descriptive, not a rule; a `Typ` is judged only against the table. |
| 4 | U4 | U11 | "Every bag in it", "every stored path in it": also below a child the table does not list? | **as meant**: yes — everything in the object outside traversed children, so `object_malformed` and `stored_path_form_unsupported` come before `examined_field_unexpected`. Both assumed this. |
| 5 | U5 | U12 | A listed key whose value is a child node | **as meant**: not a step-3 failure; step 4 names it `<path>/Val[*] (child)`. Both assumed this. |
| 6 | U6 | U13 | Matching a table path; an item listed with the other "has an index" | **as meant**: segment by segment on (name, has an index); the other indexedness is unlisted; an unlisted indexed item is written `Name[*]`. |
| 7 | U7 | U14 | "In the table's order" for missing fields | **rule added**: the type's `fields` in order; then each entry of `children` in order — its presence if `one`, then its `always` fields — occurrences in file order. Both assumed this; `expected.py` did it differently (all fields, then all children) and is corrected. |
| 8 | U8 | U17 | Recognising a later carrier that has not been checked yet (C-3) | **rule added**: a later blob counts as a carrier when it has one child `obj` holding an un-indexed Guid128 `InnerDocumentHash` equal to the hash and a child `InnerDocument`; nothing else of it is judged at that point. Both assumed this. |
| 9 | U9 | U16 | Order of the cluster checks at one object | **rule added — the sessions differ.** R1: C-1, C-4, C-5, C-6. R2: C-1, C-5, C-3, C-4, C-6. Revision 2: C-1; at a carrier C-5 (nesting) then C-4 (same hash twice), then its inner document; at a bound object C-3 then C-6. (R2's order, which is also the order of the codes.) |
| 10 | U10 | U9 | The object index reported for a D-3 breach | **rule added — the sessions differ.** R1: −1 for a wrong count, k for a child that is not `blob[k]`. R2: −1. Revision 2: −1 for every breach of D-1, D-2 and D-3. |
| 11 | U11 | U5 | A stored path's folder count: no limit, no check against the bytes that remain | **rule added** (see finding B-3): the folder count is checked like an array count (`array_too_long`, then `count_out_of_range`) and its folders are counted as elements. |
| 12 | U12 | — | No check stated at a root node itself | **as meant**: the total is checked at child counts. |
| 13 | U13 | U7 | What `{offset}` is | **no rule needed**: offsets are for the person reading and are not compared. |
| 14 | U14 | — | `version_entry_malformed` when the size is 25 but the bytes cannot be got | **as meant**: "is 25 bytes; 25 were expected". |
| 15 | U15 | U1 | A-5 has three conditions and two feature names | **rule added**: every disk condition is `multiple disks`; the locator is `zip64`; disk conditions are checked first. Both assumed this. |
| 16 | U16 | U3 | Order of `declared_entries` and `actual_entries` at A-4 | **rule added**: `declared_entries` first; `{limit}` is the one passed. Both assumed this. |
| 17 | — | U2 | Fewer than 20 bytes before the end record | **rule added**: the zip64 check is then skipped. |
| 18 | U17 | U19 | "Except the `InnerDocument` nodes below it" in the expanded counts | **as meant**: the document nodes that objects carry; a node merely named `InnerDocument` elsewhere stays in its document's own part. |
| 19 | U18 | — | `declared` under a table that lacks a kind's field | **no rule needed**: a valid table for a kind lists what `declared` reads; revision 2 says so under table validity. |
| 20 | U19 | U20 | `Plugins.txt` details | **rule added — the sessions differ on one point.** Both: no space before the id token; a name of at least one character; only U+0020 is a space; `STANDARD` in upper case only, hexadecimal in either case; a number is one or more ASCII digits. Differ: a carriage return not directly before a line feed — R1 refuses, R2 takes it as content. Revision 2: refused. `expected.py` accepted an empty name and is corrected. |
| 21 | U20 | U22 | What makes a limits file not valid | **rule added — the sessions differ.** R1: an unknown limit name, a `value` that is not an integer literal or is above 2^53 − 1, a member name twice. R2: extra names ignored; `true` and `64.0` not valid. Revision 2: R1's reading. |
| 22 | U21 | U21 | What makes a table file not valid | **rule added**: R1's list of required members; an unknown kind or value type, a duplicate type, child or field, a `type_id` that is not a lower-case GUID, a child path not below `obj`. The sessions agree where they overlap. |
| 23 | U22 | — | Argument order on the command line | **as meant**: the order shown. |
| 24 | U23, U24 | U24 | Platform limits on one array; what counts as "input bytes"; other source types | **no rule needed**. |
| 25 | — | U6 | A node's index below −1 against the comparison with its sibling | **as meant**: the range first, as §3.6 says for items. |
| 26 | — | U15 | `one` or `optional` on an indexed path | **no rule needed**: revision 1 of the table has none; revision 2 of the description says an indexed path is always `indexed`. |
| 27 | — | U18 | Any item named `InnerDocumentHash` triggers the cluster rules | **as meant**. |
| 28 | — | U23 | `total_work` "as counts accumulate" (the codes file) against "the last phase" (the description) | **as meant**: the last phase; the codes file's wording is corrected. |

## What the sessions hold wrong in the bundle

| # | From | Finding | Answer |
|---|---|---|---|
| B-1 | R1 W1 | `refusal-codes.json` says "within a phase in the order of `codes`"; the description orders the archive checks A-1 … A-12, and phases 5, 7 and 8 by entry, byte and object. | **Right.** The description is the order. The codes file's `rule` is rewritten to say so, and a case with disk number 1 and a broken directory record is added. |
| B-2 | R1 W2, R2 W3 | Nothing bounds the size of the output: inside the default limits a `tree` can be 50 to 340 MB and an `inspect` 156 MB (four million object ids in `Requirements.root`). | **Right, and it is a gap in the limits, not in a reader.** Needs a decision (below). |
| B-3 | R2 W2 | A path's folder count is bounded by nothing: 60,000,000 empty folders fit in a 58 KB archive and pass every limit. | **Right.** Row 11. |
| B-4 | R2 W1 | §3.4 says an array with "more elements than the remaining bytes can hold" is `count_out_of_range`; §3.6 compares the count with the bytes. | **Right.** §3.6 is meant; §3.4's sentence is corrected. |
| B-5 | R2 W4 | `cli.md` shows a refusal with `code` before `cause`. | **Right.** Canonical order is `cause` first; the example is corrected. |
| B-6 | R1 W3 | At the default limits a 64 MiB archive with 128 MiB of node entries peaked at 226 MiB against a 256 MiB ceiling. | **Noted**: the ceiling holds; the margin is thin. Goes with B-2. |
| B-7 | R1 W4 | The bundle's revision is the hash of a file outside the bundle folder. | **Right.** The next brief gives the revision; I verified the bundle unchanged after both sessions (`bundle.py --verify`). |

## Decision B-2 needs

The limits bound what is read, not what is written. Two ways to close it, both small:

- **O1.** An output limit in the contract (`result_bytes`), checked before anything is printed; a result that would pass it
  is refused with `work_limit_exceeded`. The tree form then needs a streaming count, which both readers can do.
- **O2.** Keep the contract; say that `tree` is a diagnostic whose size is bounded only by the input limits, and bound
  `inspect` by one more input limit (`Requirements` object ids are the only unbounded list in a result).

O1 is the complete answer and is what revision 2 proposes; it changes `limits.json`, so it is the owner's call (CP-5).

**Decided by the owner on 2026-11-23: O1** (`result_bytes` = 16,777,216, counted as the output is written). In bundle v2.

## Bundle v2 (revision `ed866007…eeb2a2`): what the sessions reported, and the answer

| # | Who | What | Answer |
|---|---|---|---|
| V2-1 | R1 N1 / W1, R2 X1 | `boundary\limit-array_elements-at` expects `bindings.ghz` to be read under `array_elements` = 4; rule C1 refuses it (paths of 10 folders). Both followed the rule. | **Right; the case was wrong.** Built from the longest array, not rebuilt when C1 came in. Corrected in v3 (10; "over" at 9). My own check that would have caught it did not exist; it does now (`expected.py`, `tree_limit_breach`). |
| V2-2 | R1 W2, R2 X2 / X3 | `CHANGES.md` names two cases not in the bundle, gives wrong counts, and says nothing of eight v1 negatives that are gone. | **Right.** Corrected in v3's `CHANGES.md`; the eight are back; a case once in a bundle now stays in every later one. |
| V2-3 | R1 W3, R2 X4 | `limits.json` `counting.total_work` says "array elements"; folders count too. | **Right.** Wording corrected in v3; no value and no revision changed. |
| V2-4 | R1 W4, R2 X5 | `canonical-form.md` §6 names `refusal-codes.json` first for the order of checks. | **Right.** Corrected in v3: the description is the authority. |
| V2-5 | R1 N2, R2 N2 | A limit `value` of `-0`. Both: not valid. | **As meant**; stated in v3 `cli.md`. |
| V2-6 | R1 N3, R2 N3 | A child path ending `[*]` without `indexed`, or the reverse. Both: table not valid. | **As meant**; stated in v3 `cli.md`. |
| V2-7 | R2 N1 | A member name twice in a table file. R2: not valid. | **Rule added** in v3 `cli.md` (R1 already held it). |
| V2-8 | R2 N7 | A keyed-bag field with `indexed` true; an empty `value_types` or `typ`. R2: not valid. | **Rule added** in v3 `cli.md`; R1 changed its table loading to match (tests first). |
| V2-9 | R1 N4 | `result_bytes` and a refusal. R1: a refusal is printed whatever the limit. | **As meant**; stated in v3 `canonical-form.md` §4 (R2 held it; its v3 tests check it). |
| V2-10 | R1 N5 | What `tree` gives for a case without `tree_code`, and for a negative. | **As meant**; stated in v3 `README.md`. Acceptance runs `tree` on files and cases that are read; `tree` on negatives is tested by the sessions only. |
| V2-11 | R2 N8 | The Python entry points take parsed dicts; duplicate names and literal forms are the command line's. | **As meant**; stated in v3 `cli.md`. |
| V2-12 | R2 N6 | A carriage return inside a line of spaces in `Plugins.txt`: refused. | **As meant** (A9: a carriage return only directly before a line feed). |
| V2-13 | R1 U12, U17, U18, U23, U24; R2 N4, N5 | No check at a root node itself; a node named `InnerDocument` not below an `obj`; `declared` under a table lacking a field; limits above 2,147,483,591 bytes in R1; an I/O error from the stream; §7 "one child `obj`" read as without an index; how much of an over-long output may be held. | **Left open** (CHANGES-v3 §E). No file in the corpus or the cases tells two readings apart, so acceptance cannot show a difference here. For the next revision of the description. |

## Bundle v3 (revision `445ceb4d…776b95`): what the sessions reported

| # | Who | What | Answer |
|---|---|---|---|
| V3-1 | R1 N1 | `cli.md` does not name four table duplicates: a value type twice in `value_types`, a `typ` value twice, a path twice in `traversed_children`, a path both a child and a traversed child. R1 refuses all four. | **Open**: R2 was not asked and may accept them. A table file is ours, not input from outside; a difference is exit 2 against a run. For the next revision of `cli.md`. |
| V3-2 | R1 N2 | A `typ` member on a `store` field: R1 ignores it. | **Open**, same standing as V3-1. |
| V3-3 | R2 V1 | "A member name twice in one object": also inside members a reader ignores? R2 refuses a duplicate in any object of either file. | **Open**: R1's reading is not known. Same standing. |
| V3-4 | R1, R2 V2 | `canonical-form.md` still says "Revision 2" though §4 and §6 changed in v3, and `CHANGES.md` does not say that is on purpose. | **Right.** Wording only; the revision should have been noted as kept, as it was for `limits.json`. Left as frozen; named in the step 3 report. |
| V3-5 | R2 V3 | Cannot check the claim that the description, table, codes, schema, vectors and development files are byte for byte v2's. | Checked by me from the two lists (`v2.sha256`, `v3.sha256`): none of those paths differs. |

## After the review of the results (Astra round 10) and bundle v4 (revision `2df9892c…c7ae57`)

Rows V3-1 to V3-3 are closed in v4's `cli.md` the way the session that met each had assumed; both readers hold them
(R1: no reader change needed, tests shown able to fail; R2: the four new invalid table forms added).

| # | Who | What | Answer |
|---|---|---|---|
| V4-1 | R1 N1, R2 V1 | §7 (revision 3): a later `blob` that holds both `obj` and an indexed `obj[k]` (likewise the hash item and `InnerDocument`): "other children do not matter" against "exactly one named `obj`". Both, apart: no carrier. | **Open, but the readers agree.** No case holds the form. The next revision says: an indexed namesake beside the named thing makes the `blob` no carrier. |
| V4-2 | R1 N2 | §7 names `reference-later-carrier-blob-extra-child` and `reference-later-hash-indexed`, which are not in the bundle. | **Right; my mistake, the same as V2-2.** They are held back. The description must not name cases at all; corrected at the next revision. |
| V4-3 | R1 N3 | `canonical-form.md` §3: "(U+0001 is written ``)" lost its escape. | **Right.** It should show a backslash followed by u0001. Wording; corrected at the next revision (the committed file is kept identical to the bundle's). |
| V4-4 | R1 N4 | "Nothing whose size an input controls beyond its stored bytes is held" cannot be met word for word by a reader with a node table. R1 reads it as: nothing held twice, nothing held that will be refused or digested. | **As meant.** To be reworded. |
| V4-5 | R1 N5 | `cli.md` is silent on a runtime's own cap under the job (.NET takes 75 % of the job's limit for its heap). | **Noted.** The bound is on the job; how a runtime divides it is the reader's to know. R1 now stays under 192 MiB. |
| V4-6 | R2 V2 | "Bounded" does not bound a cause: the longest refusal under the default limits is 25,165,969 bytes (a cause naming a 4 MiB key), inside the 32 MiB output ceiling; a limits file with a larger `string_bytes` could pass it. | **Open.** Real, and outside the default limits only. For the next revision: a cause quotes at most a fixed number of bytes of a name. |
| V4-7 | R2 V3 | The limits allow a 64 MiB archive plus 128 MiB of entries: a reader holding both sits near 192 MiB whatever it does. | **Noted.** R2's worst `inspect` is 212 MiB of 256, R1's 161. The margin is the limits' own; lowering `total_uncompressed_bytes` is the lever, and is the owner's call if wanted. |
| V4-8 | R2 V4 | A traversed path above a listed child (`obj/A` traversed, `obj/A/B` a child): R2 accepts it. | **Open**; R1's reading is not known. A table file is ours. |
| V4-9 | R2 V5 | An entry named exactly `.data` is refused; `x.data.txt` is a text entry. | **As the rule reads.** |
| V4-10 | R1 F2 | An out-of-memory error in R1 is still an exception, not a refusal. | **Noted for 4a**: a host must run a reader where an exception or a kill is contained (the acceptance worker is such a place). |
| V4-11 | R2 | Asks whether to slim its node index (about 20 MiB off its worst peak). | **No, not now**: inside the ceiling, and it touches the parser after acceptance. |

## Bundle v5 (revision `e7a3c118…15c6`): what the sessions reported

| # | Who | What | Answer |
|---|---|---|---|
| V5-1 | R1 N4, R2 V1 | Description §7, last paragraph: the path of an enclosing carrier's document is "shorter than the object's own `doc`". In `h4-clusters` they are `/0` and `/1`. | **Right; my mistake.** Wording: both readers print the carrier's document path and the expected results agree. Corrected at the next revision: "is not the path the object's own document would have had". |
| V5-2 | R1 N1, R2 V2 | `cli.md`, table files: silent on a traversed path below a traversed path. Both: not valid. | **Open, but the readers agree.** The table file is ours and has none. The next revision says it. |
| V5-3 | R1 N3, R2 V4 | §5: "the file's own text", but the rule is on the whole `{field}`. Both cut all three codes with `{field}`, also a name from the table alone. | **As meant** (the whole `{field}` text is bounded); the phrase is loose. Reworded at the next revision. |
| V5-4 | R1 N2 | The 512 bytes are counted before JSON escaping; a name of control characters gives a refusal of about 3 KB. | **As meant.** R2 measures 3,103 bytes as its longest refusal. |
| V5-5 | R2 V3 | The carrier of the document an object sits in is not in scope: an object inside may carry under the same hash (two documents); a bound one with that hash is unresolved. | **As the text says.** The bound form is a held-out case; the carrying form has no case. GH2 was not seen to write either. |
| V5-6 | R1, R2 | `CHANGES.md` section C omits five cases the bundle holds. | **Right; my mistake**, told to both before they began. `index.json` is right. |
| V5-7 | R1 | `work.expanded`: its arithmetic had assumed every bound object sits in its carrier's list. | **A real consequence of A1 that `CHANGES.md` did not flag as a change** ("needs no new rule"). R1 found it through the new fixtures and its own test; R2 moved its sums into the walk. Both agree with the expected results on every fixture and case. |
| V2-13, V4-7 | — | Still open, as before (R1 repeats U12, U17, U18, U23, U24). | Not part of this revision. |
| V5-8 | Astra R11-08 | `cli.md` does not say what a table path may look like: with a traversed path `obj/Label[*]suffix` R1 reads and R2 says the table is not valid. | **Open; the readers differ**, on a table nobody writes. The next revision states the grammar of a path and gives a shared vector. |
| V5-9 | Astra R11-07 | R1 builds the whole `{field}` text before cutting it; `cli.md` (v5) says a reader does not hold a name a cause will quote. | **Right.** Within the limits (a few megabytes), no ceiling passed. For R1's session at the next revision. |
| V5-10 | Astra R11-08 | The cause of `shared_reference_unresolved` says no earlier object of an enclosing list stores the document; for a reference to the carrier of its own document that object is earlier and does store it. | **Right; my wording.** The next revision words it by scope. |
| V5-11 | Astra R11-03 | `shared_references = 0`: both readers refuse a carrier; the expected builder read it. | **The readers are right** (C-6 counts the carrier). The builder is fixed; a case for it goes into the next bundle. |
| V5-12 | Astra R11-04 | R2's scale case binds 120,000 references to one target and stops at the 257th; it does not exercise the new sums at scale. | **Noted** for R2's session: spread references over distinct targets. No breach shown. |
