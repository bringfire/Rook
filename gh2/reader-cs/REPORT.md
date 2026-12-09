# R1 — C# reader of Grasshopper 2 `.ghz` files: report

Brought up to bundle v5 (`artifacts\rhino9-gh2\step3\bundle\v5`, revision
`e7a3c118d7ee790a5fcf2005d7ea4c6d931d0dca6ad66da9179181b28f5715c6` as announced; I did not open `v5.sha256`).
Nothing is committed, staged or stashed. I changed files in `gh2\reader-cs\` only.

## 1. Tests and the executable (v5)

Command: `dotnet test C:\UDEV\Rook\.claude\worktrees\gh2-reader\gh2\reader-cs\Rook.Gh2.Reader.Tests -c Release`

| Run | Passed | Failed | Skipped |
|---|---|---|---|
| `ROOK_GH2_FIXTURES` = the v5 bundle path | 2559 | 0 | 13 (the scale probe, opt-in) |
| `ROOK_GH2_FIXTURES` not set | 334 | 0 | 37 (24 bundle tests and the 13 of the scale probe, each skipped by name with the reason) |
| the scale probe: `ROOK_GH2_SCALE=1`, filter `FullyQualifiedName~ScaleTests` | 14 | 0 | 0 |

With the bundle: all 1,977 `fixtures\dev` files give exactly the bytes of `expected\dev`; all 141 negatives give their
code with a cause that fits the template, and as a tree give what the README says; all 33 boundary cases give exactly
`expected.json`, and as a tree are read, or refused with their `tree_code`; all 27 vectors pass.

Executable, rebuilt in Release with 0 warnings:
`C:\UDEV\Rook\.claude\worktrees\gh2-reader\gh2\reader-cs\Rook.Gh2.Reader.Cli\bin\Release\net8.0\Rook.Gh2.Reader.Cli.exe`.
Run by hand on v5: the seven new negatives (exit 3, the expected code, the new cause texts; the three long ones are
653 to 655 bytes of output and end in `…(623 bytes)`, `…(625 bytes)`, `…(2006 bytes)`); `reference-enclosing-earlier`,
`limit-cluster_nesting-under`, `limit-shared_references-under` and `requirements-64-objects` (exit 0, bytes identical
to `expected.json`, each under its own limits file).

## 2. What changed for v5

Before any change, the whole suite ran against v5 with the v4 reader: 42 tests failed — the new tests below, the five
new fixtures with a reference to an enclosing list, `reference-enclosing-earlier`, and ten negatives whose cause no
longer fitted its template.

| CHANGES item | Change in the reader | Seen to fail first |
|---|---|---|
| A1, A2 | A bound object's carrier is looked for in its own list and in every enclosing list, among the carriers that come before the way down to it. The object that carries a list on that way is not in scope. A later carrier is looked for in the object's own list only. | Yes. |
| A3 | C-4 asks whether a carrier **in scope** already carries under the hash. The same hash in two clusters' documents, or in a deeper list and then the list around it, is two documents. | Yes. |
| A4 | Each stored document has a height, complete when its last object is checked. At a bound object: nesting of its list + height of the document ≤ `cluster_nesting`. | Yes. |
| A5 | At a bound object: C-3, C-5, C-6. References are counted across lists (they already were one counter per document). | Yes. |
| `work.expanded` | Not a new rule, but my arithmetic assumed every object bound to a document sits in its carrier's list. It now adds a document's counts once for each object bound to it, in the list that object is in, and sums in the order the documents were finished. | Yes: a document used from a deeper list and then referred to twice gave 5 expanded documents, not 6. |
| A7 | `{field}` longer than 512 bytes of UTF-8 is cut to its longest run of whole characters within 512 bytes, then `…(`, the whole length, ` bytes)`. Applied to the three codes that have `{field}`. | Yes. The rows "512 bytes or fewer is written whole" passed at once; shown able to fail: with the cut at 511 the row of exactly 512 fails. |
| B2 | The two templates are those of `refusal-codes.json` revision 3. | Yes: the test that compares the embedded list with the contract's. |
| B3 | A table with a child path below a traversed child is not valid. My reader accepted such a table too. | Yes. |
| B1, A6, A8, B4, B5 | None. | — |

Seven deliberate breakages of the new code were each caught by a test and then undone: the cut at 511; the carrier of
the list itself in scope; only the own list looked at; references counted before depth; height ignoring what a
document's objects are bound to; a let-go document forgetting its height; expanded counts only where a document is
carried.

**Five bundle rows passed at once**, because the v4 reader already gave the same code: `reference-enclosing-later`,
`reference-other-branch`, `reference-deeper-earlier`, `reference-later-hash-indexed`, `reference-unresolved`. Only
their cause text changed. That the scope is not wider than the rule is held by my own tests of the same five
arrangements, which fail under the breakages above.

### Older tests of mine that had to change

- **T1** `ObjectTests.Cluster_rules`: the two reworded cause texts; and two assertions turned round — a cluster bound to
  an earlier carrier of the enclosing list was refused and is read; a carrier under a hash that an enclosing list
  already carries was read as a second document and is `shared_reference_ambiguous`.
- **T2** `V4OrderTests`, the file all "too many stored documents" tests build: its deepest carrier had the hash of
  object 0 of the top list, which is refused now. It has a hash of its own.
- **T3** `BundleTests.Multi_fault_causes_name_the_first_fault`: the reworded text of `shared_reference_unresolved`.
- **T4** `BundleTests.Every_limits_file_and_the_table_of_the_bundle_are_valid`: table revision `"3"`. No other test
  asserted `"2"` for the table; the limits' revision is still `"2"`.

## 3. Scale probe (memory was touched)

A stored document's record grew by two fields (its height, and the documents its objects are bound to), and the
reader keeps the order in which documents were finished. Nothing else that holds memory changed, so the probe ran again.

| | Worst peak | Case |
|---|---|---|
| `inspect` | 164.8 MiB (172,806,144 bytes) | 249,999 stored documents (was 160.8 MiB on v4) |
| `tree` | 138.6 MiB (145,383,424 bytes) | two node entries of 64 MB |
| time | 7.5 s | a document of one-byte deflate blocks that is expanded twice |

All 14 pass under acceptance's ceilings (268,435,456 bytes, 20 s, 33,554,432 bytes of output). The other figures are
within 1 MiB of v4's; the bundle's `digest-strings-15x4MiB` is 76.5 MiB for `tree`.

How the reader is bounded is as on v4: the file's bytes are taken once; every entry is expanded into one buffer and
not kept; `tree` is counted, then written; for `inspect` the manifests' arrays are made while the manifests are read,
`Document.root` is expanded a second time, the file's bytes are let go and collected, and only then is the document's
table (20 bytes a node) made. The floor is the file plus one expanded entry: 128 MiB at the limits, 144 MiB with the
manifests' arrays. A .NET runtime caps its heap at 75% of a job's limit (192 MiB here). Still as on v4: for a file
of 16 MiB or more `Inspect` forces one full collection; an out-of-memory error is an exception, not a refusal.

## 4. Where v5 is unclear, silent or wrong

- **N1** — `contract\cli.md`, table files (B3): it names a **child** path below a traversed child. It is silent on a
  **traversed** path below a traversed path (`obj/A` and `obj/A/B` both in `traversed_children`). I treat that as not
  valid too. The bundle's table has none.
- **N2** — format description §5 (A7): the 512 bytes are of the text, before it is written as JSON. A name of control
  characters is six bytes each in the refusal (`\u0001`), so a refusal can be about 3 KB, not about 650 bytes. I
  measure the text as UTF-8, as §5 says, and do not count the escapes.
- **N3** — format description §5 (A7): "the whole `{field}` text" is bounded whatever it is made of. My reader cuts a
  `{field}` that comes from the table alone (a wrong type, a missing field) in the same way, though that text is
  not "the file's own". The bundle's table has no name that long.
- **N4** — format description §7, last paragraph: "for an object bound to a carrier of an enclosing list that path is
  shorter than the object's own `doc`". One list up it is as long: object 0 of document `/1` bound to `/0`. I print
  the carrier's document path, whatever its length; the expected results agree.
- **N5** — `CHANGES.md` section C does not list five cases the bundle holds (as your message said):
  `reference-later-hash-indexed`, `reference-unresolved`, `limit-cluster_nesting-under`,
  `limit-shared_references-under`, `requirements-64-objects`. I went by `index.json`.
- **Assumptions that stay mine, unchanged:** U12 (no check at a root node before its child count), U17 (a node named
  `InnerDocument` that is not a child of an `obj` stays in its document's own part), U18 (`declared` member `null`
  under a table whose kind lacks the field), U23 (`archive_bytes`, `entry_uncompressed_bytes` and `result_bytes` act
  as min(limit, 2,147,483,591)), U24 (an I/O error of the stream and a null argument are thrown).

Nothing in v5 that I believe changes a result wrongly.

## 5. What I opened outside `bundle\v5\` and `gh2\reader-cs\`

Nothing: no other bundle, not `v5.sha256`, not `gh2\reader-py\`, not `gh2\contracts\`, `gh2\support-*` or
`gh2\acceptance\`, not the shared notes folder. I ran `dotnet`, file reads inside those two folders, and `git status`
(one of them for the whole worktree: it listed the names of your changed files and the Python reader's; I opened
none). Every file the tests make is under the test project's own output folder.

## 6. Earlier rounds, for the record

- **v1:** the reader was written from bundle v1; its report listed 24 assumptions (U1–U24) and four bundle issues.
- **v2:** folder counts checked like array counts and counted as elements; `result_bytes`; eighteen limits; object
  index −1 for every D-3 breach; C-5, C-4, C-6 at a carrier.
- **v3:** stricter table loading.
- **v4:** `.data` entries refused; the later carrier said exactly (my look-ahead was wrong both ways); the reader made
  bounded — the v3 reader ran out of memory on 7 of 11 worst-case files under the job ceiling. `ScaleTests.cs` is
  the probe: with `ROOK_GH2_SCALE=1` it runs the Release command line in a Windows job object on files made to be as
  bad as the default limits allow; `ROOK_GH2_SCALE_MEMORY` sets a smaller ceiling. Under a ceiling of 192 MiB every
  case passed on v4; under 176 MiB `inspect` failed on the two cases with two full node entries.
- The library has no `PackageReference`. The zip container, the CRC-32 and the inflater are the reader's own code,
  because rule A-11 needs the number of compressed bytes a stream used.
