# Step 3 report — the `.ghz` format description, the examined-types table, and two readers

2026-11-23, revised the same day after a review of the results (Astra round 10) and bundle v4. Grasshopper 2 build
9.1.26315.13001 (Rhino 9 WIP). Plan: `docs\superpowers\plans\2026-11-23-rhino9-gh2-step3-format-and-readers.md`.
Every ruling and finding, in order: `artifacts\rhino9-gh2\step3\progress.md` (the ledger). This report says what was
shown, by what, and what was not.

**In one paragraph.** Two readers, written apart from one frozen bundle, give the same bytes as each other, as the
expected results and as McNeel's own library for every one of 3,896 files GH2 wrote that are read, and refuse 174
made files with the fixed code. That was true at bundle v3 and was committed. A review of the results then found
eleven faults that this acceptance could not see — among them a file of 6 KB that ended one reader at its memory
ceiling, and a bug in the committed containment helper. All eleven held. They are fixed, acceptance passes again on
bundle v4, and the fixes are committed as `73b184be` (local only). The owner's seven hand-saved files then came
(Task 15, section 4a): both readers do on them what was fixed beforehand — five read, two refused — and the two
refusals show one field the table lacks and one cluster form the description does not support. A second batch of
four hand files followed, with the same outcome (two read, two refused, as fixed beforehand), and a probe of where
GH2 looks for a shared inner document. Bundle v5 — table revision 3, description revision 4 — takes all of it up:
both readers were brought to it by their sessions, and on corpus v4 they read all eleven hand files and agree with
what GH2 reports for each (section 4b). The v5 work is committed as `e289652f` (local only).

## 1. What exists now

| Thing | Where | State |
|---|---|---|
| Format description, revision 3 | `step3\description\format-description.md` (local) and in bundle v4 | Byte rules unchanged since revision 1 |
| Contract: canonical form (revision 3), command line, result schema, 40 refusal codes in 10 phases, 18 limits, examined-types table revision 2, 27 canonical vectors | `gh2\contracts\` (branch) | As in bundle v4 |
| R1, a C# reader (.NET 8, no package reference) with a console host and tests | `gh2\reader-cs\` (branch) | Written by its own session from the bundle only |
| R2, a Python reader (standard library only) with tests | `gh2\reader-py\` (branch) | Written by another session from the bundle only |
| Provider prediction and trusted-root containment, Python and C# | `gh2\support-py\`, `gh2\support-cs\` (branch) | 56 and 57 tests |
| The bounded worker and the cross-reader regression test | `gh2\acceptance\` (branch) | |
| Corpus, cases, expected results, bundles, tools, acceptance outputs | `artifacts\rhino9-gh2\step3\` (local, git-ignored) | |

Nothing here is wired into Rook, and nothing is part of a release.

## 2. Bundles

A bundle is everything a reader session received. Its revision is the SHA-256 of its file list.

| Bundle | Revision | Files | Why it was made |
|---|---|---|---|
| v1 | `a1acf9adcf1d7a459fc53dd117a4660e99d689029ac996ca7a4020bcf62d106a` | 6,231 | The first freeze. Both readers were written from it |
| v2 | `ed866007bfa650d1ec8a09c1cf0d61839e7fa4592dae8a130a1daf202eeeb2a2` | 6,267 | After acceptance of v1: ten rules the sessions had to assume, three corrections, two new bounds, table revision 2 |
| v3 | `445ceb4da28b20562ad480644657c84d3eaca76c10611f780cbd3ccf2c776b95` | 6,283 | A correction of v2: one wrong case and v2's own change list. Accepted; commit `b6b67102` |
| v4 | `2df9892cfbe9c8e04fa7d460ce38d9e9b1035cf3fccd5ce03989b68a10c7ae57` | 6,305 | After the review of the results: `.data` entries refused, the later-carrier rule said exactly, one reading of the file, a stated memory bound. Accepted; commit `73b184be` |

`bundle.py --verify` re-hashes each bundle against its list; all four match after the last session ended. Bundle v4
holds 1,969 development fixtures with expected outputs, 133 negatives, 29 cases to be read, 34 limits files.

## 3. What each reader session had, and opened

Each session had **its bundle**: the description, the contract, 1,969 fixture files with their expected outputs, the
development cases. It did not have the other reader, the held-out or reserve files, McNeel's library's output, or any
research material. Paths opened are self-reported by each session; they were not logged independently.

- **R1:** the bundle folder of the day, `gh2\reader-cs\`, the NuGet cache (folder names), temp folders for its tests.
- **R2:** the bundle folder of the day, `gh2\reader-py\`, the interpreter, the system temp folder. At v4 it also
  exported its own committed reader with `git archive HEAD` into its scratch folder, to run its new tests against it.
- Known and accepted: a session started in this project carries the project's `CLAUDE.md` and memory index in its
  context. They hold pointers, no format knowledge.
- Checked by me at v1: the C# library's project has no `PackageReference` and uses `System.*` only, with no
  `ZipArchive`, `DeflateStream`, process or network type; the Python package imports only the standard library. Not
  re-checked after the v4 rewrites.

## 4. Acceptance of bundle v4

One run on every file and every made case: 8,093 commands per reader, each in its own job with 268,435,456 bytes of
memory, 20 seconds and 33,554,432 bytes of output. `step3\report\acceptance-v4.json`: 4,146 units, 33,125
comparisons, **0 failures**. The run was made on the worktree before the commit; no file under `gh2\` changed between
the start of the run and commit `73b184be` (checked by modification times, and the tree was clean after it), and the
file records that commit. (The v3 run, on commit `b6b67102`: 8,074 commands, 32,984 comparisons, 0 failures;
`acceptance-v3.json`.)

| Test | What was compared | Development | Held out | Reserve | Cases |
|---|---|---|---|---|---|
| T-1 | Each reader's `inspect` equals the expected output, byte for byte | 1,953 files | 1,723 | 220 | 51 (29 / 22 held out) |
| T-1 | The two readers' `inspect` outputs are the same bytes | 1,953 | 1,723 | 220 | 51 |
| T-1 | The two readers' `tree` outputs are the same bytes | 1,953 | 1,723 | 220 | 49 |
| T-1 | Files refused for a left-out subtree: each reader's refusal equals the expected one, cause included | 16 | 8 | — | — |
| T-3a | Each reader's `tree` equals McNeel's library's reading, as canonical bytes | 1,953 | 1,723 | 220 | 49 |
| T-2, T-3b, T-3c | Each reader's outputs against what GH2 reported on reopening and the hand-written bindings expectation | 0 differences (coverage below) | | not applicable | |
| T-4 | Every run ended by itself | all | all | all | all |
| T-4 | At or under a limit: read by both. Over: refused by both with that limit's code | | | | 51 read, 19 refused |
| T-4 | A refusal for a passed limit names that limit and its value (new at v4) | | | | 19 cases, both readers |
| T-4 | A tree longer than `result_bytes` while the inspection result fits: `tree` refused by both | | | | 2 |
| T-6 | Negatives refused by both with the fixed code, a cause of its template, the same refusal apart from offsets | | | | 174 (133 / 41 held out) |
| T-6 | The format-version-1 file refused as `format_version_unsupported` by both | | 1 | | |

- **Shown able to fail on this run:** one byte of R2's output altered gives 2 failures; one manifest value altered in
  an expected file gives 2 failures.
- **Worker figures:** largest memory peak 74 MB (R1) and 78 MB (R2), both on the fifteen 4 MiB strings case; longest
  run 1.2 s; largest output 276,166 bytes.
- **What "held out" means here.** The 41 held-out negatives and 22 held-out cases were never in a bundle as a case.
  But most held-out *cases to be read* are a file the sessions already had, under another limits file: 18 of the 20
  at v3, and 5 of the 39 negatives. They test a new decision about familiar bytes.
- **The reserve is no longer unseen.** It was opened once, at the acceptance of v1, and table revision 2 was built
  with it. Its unseen result is in section 5.
- **What the comparison with GH2's own report covers** (the tool now prints it): 112 generated fixtures, 128
  documents, 308 objects by instance and type id, 34 Listens with every slot. Of 63 Shouts, **one** stores stream
  settings; the other 62 compare GH2's defaults. Data From File active slot: 5 stored, 4 default. Image address: 1.
  Data To File: 1. Six generated fixtures have no reopening record and are not compared.

## 4a. The owner's hand-saved files (Task 15)

Full account: `report\editor-saved.md`. Comparison data: `report\editor-vs-interface.json`. Second acceptance run:
`report\acceptance-corpus-v2.json` (corpus v2 = v1 and seven files `source: hand`).

- **Before any reader ran**, each file's expected result was built from McNeel's tree and the frozen table: five
  read, `h4-clusters` refused `shared_reference_unresolved`, `h5-files` refused `examined_field_unexpected`.
- **Both readers gave exactly that.** 8,105 runs per reader over corpus v2 and the made cases, 33,183 comparisons,
  0 failures; the five read files also agree with what GH2 reports on opening them (13 objects, 2 Listens, 1 Shout).
- **F1, `h5-files`:** the editor stores a layout bag (`CustomValues` with `Attr.Bounds`) on the output parameter of
  Data From File. The row does not list it. An unlisted field of an examined type.
- **F2, `h4-clusters`:** a cluster inside a cluster refers, by hash, to the document carried by a cluster of the
  enclosing list. The description binds only within one list and names this form as unsupported for lack of a
  witness. GH2 reads it and gives that cluster the three objects. A form with no rule.
- **Editor against interface:** saved with every content flag, the interface writes every named item the editor
  wrote; beyond the generator's default flags the editor's file has `canvas.png`, the undo history and (not
  always) two projection items; a second save changes nothing.
- **Not started:** table revision 3, description revision 4, bundle v5. They are the owner's call (section 14).

## 4b. The second batch, the lookup probe and bundle v5 (2026-11-24)

Full account: `report\editor-saved-2.md`. Acceptance: `report\acceptance-corpus-v3.json` (the v4 readers on corpus
v3) and `report\acceptance-v5.json` (the v5 readers on corpus v4).

- **Batch 2, v4 readers unchanged:** `h7` and `h7b` read, `h8` and `h9` refused, each as fixed beforehand; 8,111
  runs per reader, 33,217 comparisons, 0 failures.
- **F3, `h9`:** a pasted cluster's parameters carry a second layout key, `Attr.Pivot`. `h8` is F1 again.
- **Probe P-15:** GH2 writes a cluster that stores only a hash exactly when a carrier comes earlier in the same list
  or in an enclosing list; otherwise it stores the document again (seven arrangements, GH2's own save and open).
- **Description revision 4:** the carriers in scope (§7); a document counts at the depth it is used; `{field}` in a
  cause is at most 512 bytes of text. **Table revision 3:** 14 additions on parameter bags, 10 of them by rule E-2,
  which is the author's and not the owner's.
- **Bundle v5** (revision `e7a3c118…15c6`): both sessions implemented it test first; their counts reproduce (R1
  2,559 / 334, R2 4,831 / 456).
- **Acceptance on corpus v4** (3,946 files, 239 made cases): 8,160 runs per reader, 33,439 comparisons, 0 failures.
  All eleven hand files and all fourteen lookup files are read by both readers and agree with GH2's report; nine
  of the hand files and eight of the lookup files had never been given to a reader session.
- **Faults of mine found on the way:** the bundle's change list names 8 new cases and the bundle carries 13; one
  wrong sentence at the end of §7; and the expected builder named the key instead of the child in one cause, since
  bundle v1 (fixed; no expected output changed).
- **Astra's round 11** (read-only, after acceptance): the result holds; no undercount, no reader disagreement on the
  cluster rule. Three faults in my checking tools were fixed (acceptance evaluates the same). One claim wider than
  its evidence was then measured: three more arrangements, one with two carriers and a reference, all as the rule
  predicts; GH2 refuses a cyclic assignment. Items that need a reader or a rewording wait for the next revision
  (`reader-assumptions.md`, V5-8 to V5-12). No bundle v6.

## 5. Every failure on the way, and how each was classified

No reader was edited by me at any point. Each failure was classified before anything changed.

| # | Where it showed | What | Whose fault | What changed |
|---|---|---|---|---|
| F1 | v1, development + held out + cases: 1 of 31,084 comparisons | `blob-index-gap`: same code, R1 names object 1 and R2 object −1 | The description was silent | A rule in revision 2, with the case |
| F2 | v1, the reserve, first opening: 4 of 220 files refused by both readers, with exactly the expected cause | Four files GH2 wrote fell outside table revision 1 | The table was incomplete | Table revision 2 with these witnesses and rule E-1 (the owner's decision) |
| F3 | v1, the reserve | 4 false failures: two files of one family shared an id | My harness | Rows looked up by position; corpus ids made unique |
| F4 | v1, both sessions' reports | Nothing bounded the output; a path's folder count was unbounded; the codes file contradicted the description's order | The contract and the description | Revision 2 (`result_bytes` by the owner's decision) |
| F5 | v2, both sessions' reports, apart | `limit-array_elements-at` expected a file to be read that a rule refuses | My case | Corrected in v3; the check that would have caught it now exists |
| F6 | v2, found while correcting its change list | Eight negatives the sessions had in v1 were counted as held out in v2 | My case generator | A case once in a bundle stays a development case |
| F7 | T-6 spot check at v1 | `LoopRepeatPin.ghz` refused under table revision 1 | The same table gap as F2 | Read under revision 2; compared again at v3 (section 7) |

**On the first unseen opening of the reserve (v1), the description's byte rules held on all 216 files that were
read:** both readers gave the expected output and McNeel's reading, byte for byte. The four refusals were table gaps.

### Found by the review of the results, after acceptance of v3 had passed

Astra (a second model, read-only) read the report, the description and both readers' code. It reported eleven
findings. I checked each by a probe or by reading the code it named before changing anything
(`tools\astra10_probes.py`, `out\astra10\results.json`). **All eleven held.** None had been visible to acceptance.

| # | What | Whose | How it was checked | What changed |
|---|---|---|---|---|
| R10-01 | Both containment helpers lower-cased path segments: in a case-sensitive folder, trusting `Trusted` admitted its sibling `trusted` | Mine, in committed code | A test with two real sibling folders failed in Python and in C# | Names are compared exactly as the operating system reports them. 27 older cases unchanged |
| R10-02 | The approved design refuses an unlisted entry ending `.root` **or `.data`**; the description named `.root` only | Mine (the description) | A file with an extra `.data` entry holding a node tree was read by both readers | Revision 3 refuses it; both readers changed |
| R10-03 | A 6,459-byte archive (one 4 MiB string in an array of 65) ended R2's `tree` at the memory ceiling, 273 MB. R1 read it but sat at its runtime's cap on the largest variant | The readers, against the contract | Run under the acceptance worker | The contract states the bound. R2 fixed this and three more memory faults its own probe found; R1 found it ran out on 7 of 11 worst-case files it built, and was reworked |
| R10-04 | The contract called `work.expanded` "what GH2 would build" | Mine (wording) | Reading | It is the format's counting model. What GH2 allocates was never measured |
| R10-05 | R2 parsed the file and read it again for its hash: a file changed in between gets the hash of other bytes | R2 | Reading the code; not reproduced by a race | The contract requires one reading; R2 takes the bytes once |
| R10-06 | My comparison with GH2's report skipped a setting whenever the reader's own output had null there | My tool | A known setting nulled in a copy of an output: 0 differences reported | Null is allowed only where GH2 reports that setting's default. The three tampers now fail |
| R10-07 | My expected-result builder answered a manifest with more than 64 object ids with a refusal | My tool | New cases with 65 and 300 ids: the builder refused them; both readers list all | The ids are taken from the bytes and must hash to the digest McNeel's reading gives |
| R10-08 | Four checks proved less than their labels: a refusal's limit name was not checked; the negatives check does not cover phases 1 to 6; the cross-reader test accepted any identical tree; the v1 spot check was carried forward on a false reason | My tools and this report | Reading; each fixed check shown able to fail | Limit name and value now checked; coverage printed; one tree fixed from McNeel's reading; the spot check re-run |
| R10-09 | The two readers gave different codes for a cluster reference whose carrier comes later, in two arrangements | The description was ambiguous | Two probe files: the readers differed on both | Revision 3 says the rule exactly; four cases; R1's look-ahead rewritten |
| R10-10 | "Held out" overstated: most held-out cases reuse a file the sessions had; the report said "from the text alone" | This report | Counted by hash | Sections 3, 4 and 11 corrected |
| R10-11 | Rule E-1 allows 24 stamp-key and type combinations and files show 10; "never a wrong reading" was too strong; `declared` does not carry the names a Listen or Shout matches by | This report and the table account | Counted from the table | Sections 9 and 13 corrected |

After the fixes, all 14 probe files give the same code or the same bytes from both readers.

## 6. Named defects (T-5)

Seven defects are planted, one at a time, in a copy of each reader, and that reader's own tests are run with the
bundle. A defect no test catches is a missing test. Run on the v4 state of both readers
(`step3\report\named-defects.json`; two anchors had moved in the rewritten readers and were re-pointed): **all 14
caught.**

| Defect | R1: failing tests | R2: first failing test |
|---|---|---|
| A declared field dropped | 5 | a development fixture |
| The second of a duplicate item accepted | 2 | `duplicate-indexed-item` |
| A hash-only reference bound to the wrong document | 7 | a development fixture |
| One limit raised by one | 2 | `limit-node_depth-over` |
| An unlisted field of an examined type skipped | 3 | `examined-unlisted-item` |
| An unlisted field inside a child skipped | 1 | `examined-unlisted-item-in-child` |
| A later check answered before an earlier one | 4 | `multi-wrong-type-and-unlisted-earlier` |

R2's suite is stopped at its first failure, so its column is one test by construction. The check credits any failing
test after a successful build; the tests that failed are the ones named here. Every catch is by a test that needs
the bundle: without `ROOK_GH2_FIXTURES` the fixture-free tests would not catch all seven.

## 6a. The readers' own tests, re-run by me at v4

| Suite | With the v4 bundle | Without it |
|---|---|---|
| R1, `dotnet test gh2\reader-cs\Rook.Gh2.Reader.Tests -c Release` | 2,505 passed, 13 skipped (its scale probe, opt-in) | 312 passed, 33 skipped by name |
| R2, `python -m pytest gh2\reader-py\tests -q` | 4,767 passed | 440 passed, 61 skipped with the reason |
| Support, Python and C# | 56 and 57 passed | the same |
| `gh2\acceptance\test_cross_reader.py` | 10 passed | 5 passed, 5 skipped by name |
| `gh2\acceptance\test_bounded_run.ps1` | 13 checks pass | the same |

These are the counts each session reported. Not re-run by me: either session's scale probe (section 10).

Each session says plainly where a test could not fail first. R2: its bundle tests at v1 were written after the
reader; several v3 and v4 tests passed on the unchanged reader, and it showed them failing by removing the check or
applying a wrong reading in a scratch copy. R1: its B2 and B3 tests at v4, shown failing by breaking the reader on
purpose. The cross-reader test was also written after the readers; it fails on a bundle copy with altered
expectations (3 of 4 bundle tests) and on a wrong tree hash.

## 7. Fresh opening in Rhino 9 (T-6 spot checks)

19 files were opened fresh in Rhino 9 at v1 and GH2's report of each was saved. Each reader's `inspect` is compared
with that report: object count, type ids, each Listen's paths, the other kinds' locations.

- **At v1:** 17 files agree for both readers; `LoopRepeatPin.ghz` was refused (the table gap F7).
- **Compared again with the v3 readers** and the stricter comparison, against the same saved reports: 18 files agree
  for both readers, `LoopRepeatPin.ghz` among them. Not repeated with the v4 readers.
- **One file differs, as before, and is a finding: `ThicknessDisplay.ghz`, object 1.** The file stores a type id that
  is in this build's catalogue, and GH2 opened the object as a placeholder. The readers report what is stored. So
  "the stored type id is one this build has" does not mean GH2 builds that type on opening.

## 8. What the reader sessions assumed, and the answers

`step3\report\reader-assumptions.md` has every row: 28 assumptions and 7 bundle findings at v1, 13 rows at v2, 5 at
v3, 11 at v4.

- At v1 the two sessions assumed differently in four places. Each got a rule, and a case where a file can show it.
- The three open rows about what makes a table file not valid are closed in v4; both readers hold them.
- **Still open** after v4, none with a file or case that tells two readings apart:
  - seven assumptions about inputs outside the corpus (row V2-13);
  - a later `blob` holding both `obj` and an indexed `obj[k]` (V4-1) — both sessions, apart, read it as no carrier;
  - a refusal's *cause* is not bounded: it can quote a 4 MiB name. Under the default limits the longest is 25 MB,
    inside the 32 MiB output ceiling; a limits file with a larger `string_bytes` could pass it (V4-6);
  - a traversed path above a listed child in a table file (V4-8).
- **Two slips of mine in bundle v4**, found by the sessions: the description names two cases that are held back, and
  `canonical-form.md` lost one escape sequence in a sentence. Wording only; left as frozen, to correct next revision.

## 9. The examined-types table, revision 2

Six types are in it: Listen, Shout, Data To File, Data From File, the image sampler, Cluster. Account, with a witness
for every field: `step3\report\table-account.md`.

- **Left out, on purpose:** the subtrees `PersistentData`, `HardMetaData`, `SoftMetaData`. `PersistentData` stores
  an assembly-qualified .NET type name; a table row constrains path, name and value type, not values, and cannot
  bound a type name. What GH2 does with that name on reading was not observed. **A file whose Listen, Shout, Data To
  File input or cluster input carries typed-in data is refused** (`examined_field_unexpected`): 24 corpus files, all
  made for this purpose; none of the shipped examples. The owner decided this stands for step 3 and is to be closed
  by a probe and a table revision before step 4a ships.
- **Rule E-1 (the owner's decision):** the editor's four stamp keys are allowed, optional, at `obj/CustomValues` of
  all six types. That is 24 combinations of key and type; files show 10 of them. The other 14 are allowed by the
  rule, not by a witness.
- **What a row decides:** which fields may be present, where, and of which stored type. An unlisted field is refused
  with the field named. A row does **not** look at a value: an unfamiliar value at a listed field is passed on as
  stored.
- **What the table has never been checked against:** a file made by hand in the GH2 editor, and any unseen file
  since revision 2 (revision 1 failed its first unseen check on 4 of 220 files, 2 of 64 shipped examples; revision 2
  was then built with the reserve). The owner's hand-saved files (Task 15, section 4a) were the next check: they found
  one field revision 2 lacks (the layout bag on a Data From File output) and used 8 of rule E-1's stamp combinations
  that no earlier file had shown.

## 10. Limits and scale

`gh2\contracts\limits.json`, revision 2: 18 limits, each with the largest value in the corpus and its headroom.

- **Tight (under tenfold):** `node_depth` 64 against 16 in the corpus; `cluster_nesting` 16 against 2.
- Next closest: `declared_entries` and `actual_entries` 64 against 4 (16 times); `array_elements` 4,000,000 against
  135,596 (29 times); `result_bytes` 16,777,216 against 276,166 (60 times). Every other limit has more than a
  hundredfold headroom. `expanded_bytes` has no corpus figure.
- **Acceptance does not measure behaviour near the default limits.** The corpus is small: its largest file is 112 KB,
  and the largest made case 64 KB.
  That is how the fault R10-03 stayed hidden through three acceptances.
- **Scale figures are the sessions' own, on files each built at the default limits, not repeated by me:**

| | Worst `inspect` | Worst `tree` | Slowest command |
|---|---|---|---|
| R1 | 160.8 MiB | 138.8 MiB | 7.5 s |
| R2 | 212 MiB | 193 MiB | 7.9 s |

- The ceiling is 256 MiB and 20 s. The limits themselves allow a 64 MiB archive plus 128 MiB of expanded entries, so
  a reader that holds both sits near 192 MiB whatever it does. R1 says it cannot rule out a slower input than the one
  it built, and that an out-of-memory error in it is still an exception, not a refusal.
- `work.expanded` is the format's own count of what following every reference goes through. It is not a measure of
  what GH2 allocates when it opens the file; that was never measured.

## 11. Provenance, as it stands

The statement is §0 of the description:

- The author of the description (this session) saw the layout before, on 2026-11-21 and 22, in McNeel's compiled
  reading library. That is disclosed.
- It was used only as a guess to test. Every byte rule was derived again from raw bytes, controlled pairs of saves,
  and a walker that stops at the first byte no rule covers (7,387 of 7,388 node entries; the other is format
  version 1).
- McNeel's library was used through its public output only, to corroborate what a value means.
- One rule is not from a file: an entry ending `.data` is refused because the approved design reserves that suffix
  (the design took it from a static reading of McNeel's library). The description says so. It is a refusal, not a
  layout rule.
- **The two readers are independent implementations from the same labelled bundle** — the description, the contract
  and 1,969 fixtures with their expected outputs — written by two sessions that did not see each other's work. Not
  "from the text alone".
- **The reserve, exactly.** The description's author did not read the node content of reserve files before
  acceptance, with one slip: an early probe opened three reserve fixtures, and I read one comparison line of each;
  the copies were deleted and the tool now refuses reserve paths. Container-level facts of every archive, the
  reserve included, were read for the zip census (flags, methods, entry names, sizes).
- **What the statement does not claim:** that the description is free of that prior sight. It claims each rule is
  backed by a file or stated as a refusal, and that two readers written from the bundle read 3,896 files as McNeel's
  library does.

## 12. What is not shown

- **L1.** Files made by hand in the editor: eleven were checked (sections 4a, 4b). They found three gaps, all taken
  up in bundle v5, and the table was built with all eleven, so nothing is unseen for the table. More files would
  likely find more. No editor-made file holds a `..\` relative form or a streaming Shout (two tries each), a hidden
  wire, or a stamp on a parameter — which rule E-2 allows without a 9.1 witness.
- **L2.** Where the two readers, the expected results and the cases rest on one source — the description's meaning
  of a field, and the table — a shared mistake passes every test. The review found two of that kind (R10-02,
  R10-07) after acceptance had passed. Expect more. T-3a covers the node tree against McNeel's library for every
  file; the meaning of `declared` is covered against GH2 only as far as section 4's coverage line goes — for a
  Shout's stream settings, one fixture.
- **L3.** `work.expanded.bytes` in the expected results uses byte spans from my own walker. The two readers agree
  with it; nothing independent of the description checks it. And the expanded counts are a model, not GH2's cost.
- **L4.** Trees of the 24 refused files are not compared (their `inspect` refusals are).
- **L5.** Exit code 2 (a table or limits file that is not valid, wrong arguments) and `tree` on negatives are tested
  by each session's own tests, not by acceptance.
- **L6.** Negatives of phases 1 to 6 are checked by the two readers only; my pre-reader check covers phases 8 to 10
  by code and phase 7 only as "does not parse".
- **L7.** A to-be-read case under a changed `string_bytes` or archive limit is checked by the two readers only.
- **L8.** Behaviour near the default limits rests on each session's own scale probe (section 10).
- **L9.** Provider prediction is corroborated by whose value a consumer received, not by which file GH2 opened. The
  file trace that would show the latter was deferred, by the owner's decision, to before step 4a or 1b.
- **L10.** Containment was wrong for case-sensitive folders until the review found it; its tests cover junctions, a
  swap and case-sensitive folders, not symbolic links or network paths.
- **L11.** One build of GH2, one machine. The test suites were not tried on a fresh checkout (section 13a).

## 13. What later steps can and cannot rely on

| Step | Can rely on | Cannot rely on |
|---|---|---|
| **3s** (`structure` in R2) | The node tree both readers give is McNeel's reading for every corpus file; documents, objects, clusters and shared inner documents as the description states them | Any meaning of ports, wires or groups: none is in the description yet |
| **4a** (the bridge) | A refusal is a named code with its cause; an inspection result names every examined object and what it declares, as stored; the limits are enforced by both readers; `archive.sha256` is of the bytes that were parsed | That a stored type id means GH2 builds that type (section 7). That a result is permission to open or solve. That passing the limits bounds what GH2 allocates. That a reader cannot be killed or throw on memory: run it where that is contained. `PersistentData` (to be closed before 4a ships). That an editor-made file is read: two of seven are refused until the next revision (section 4a). That `manifests.agree` means the plug-ins load: it compares the two lists of plug-in ids, nothing more. That a parameter count beside indexed children is cross-checked: it is not |
| **4b** (the project index) | `declared` for the six types, as stored; `predict_provider` for the forms step 1a recorded | Which file GH2 actually opens (L9). Which provider a consumer matches **by name**: `declared` carries a Listen's slots and a Shout's stream settings, not the names they match by. Links inside left-out subtrees |
| **4c** (GraphRoots prototype) | R1 as a library with no dependency beyond .NET | The licence question below; `structure`, which does not exist yet |

## 13a. What is on the branch, and what is local

- **Branch `feat/gh2-reader`** (worktree `C:\UDEV\Rook\.claude\worktrees\gh2-reader`, from `main` at `caa6c8aa`):
  two commits, everything under `gh2\` and nothing else, each on the owner's word of 2026-11-23.
  - `b6b67102` — 76 files: the readers, contract and tests as accepted on bundle v3.
  - `73b184be` — 34 files: the fixes after the review, as accepted on bundle v4 (both readers' changes are 27 of
    the 34; the rest is the containment fix with its tests, the tightened cross-reader test and two contract
    files). **Use this one:** `b6b67102` holds the containment bug R10-01 and readers that fail R10-02, R10-03,
    R10-05 and R10-09.
  - `e289652f` — 21 files: bundle v5 as accepted (section 4b), on the owner's word of 2026-11-24: four contract
    files (table revision 3, refusal codes revision 3, `cli.md`, `canonical-form.md` revision 4) and both readers'
    changes (7 files under `reader-cs\`, 9 under `reader-py\`). **Use this one for files made in the editor.**
- **Not pushed (the branch has no upstream). No pull request. Not merged.** The working tree is clean.
- **Local and git-ignored** (`artifacts\rhino9-gh2\step3\`): the description, the corpus list, the made cases, the
  expected results, the four bundles, every tool, the acceptance outputs and this report. A clone of the branch has
  the readers and the contract but **no fixture**: its fixture tests are skipped by name until `ROOK_GH2_FIXTURES`
  points at a bundle.
- **Not in the repository on purpose:** the corpus files (shipped examples are McNeel's and are read in place).
- **One thing to know about the checkout:** the repository converts line endings on checkout. The committed text
  files will be CRLF in a fresh working copy. Where code under `gh2\` reads a committed contract file it parses it as
  JSON, and the bundle carries its own copies, so nothing found depends on those bytes; but a hash of a checked-out
  contract file will not equal the bundle's. Not tried: the test suites on a fresh checkout.

## 14. Decisions for the owner

- **D1 — before anything here is merged or published:** the licence question now covers the two readers, the
  contract, the table and the test vectors, all derived from observing McNeel's format and files. Open.
- **D2 — decided 2026-11-24:** the v5 work is committed locally as `e289652f` (no push, no pull request, no merge);
  rule E-2 stays with its two stamp keys; what Astra's round 11 left for a next revision goes into the
  `PersistentData` revision before step 4a (D3), not into a bundle v6 now.
- **D2b — N1 for step 4a.** An editor-saved top-level `Listen` can store a relative form that leads nowhere beside
  a right absolute form. A-5 as written would refuse such files for solve-capable operations. With it: H5 reads and
  writes the same file; a stream path can be stored with streaming off; which provider GH2 read was not traced.
- **D3 — `PersistentData`:** a probe of what GH2 does with the stored type name, and a table revision, before step
  4a ships (already decided; listed so it is not lost).
- **D4 — the file trace** (which file GH2 opens for a provider): before step 4a or 1b (already decided).
- **D5 — the memory margin.** R2's worst case is 212 MiB of 256. If a wider margin is wanted, the lever is
  `total_uncompressed_bytes` (134,217,728 today), which is a limit and so the owner's call.
- **D6 — `D:\rook-step3-scratch\`** (a few kilobytes from a cross-drive attempt): the tool blocked its removal; it is
  the owner's to delete.
