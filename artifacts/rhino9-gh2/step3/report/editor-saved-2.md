# The second batch of hand-saved files, the lookup probe, and bundle v5

Date: 2026-11-24. Rhino 9.1.26315.13001. Follows `editor-saved.md` (batch 1) and `hand-batch-2.md` (the checklist).
Ledger: `..\progress.md`. Sections 1 to 5 were done with the readers at commit `73b184be`, unchanged (bundle v4,
table revision 2). Section 6 on is the revision.

## 1. Result

- **Four archives arrived** (`h7-consumer-sub`, `h7b-pick-first`, `h8-stream-image`, `h9-cluster-siblings`). Their
  expected results were fixed before a reader ran (`corpus\corpus.v3.json`, `hand2_fixed_utc`).
- **Both unchanged readers gave exactly those results:** `h7` and `h7b` read; `h8` and `h9` refused. Full run over
  corpus v3: 8,111 runs per reader, 33,217 comparisons, 0 failures (`acceptance-corpus-v3.json`; one altered byte
  gives 2 failures).
- **The two refusals are the contract's again, not a reader's:** `h8` is F1 a second time; `h9` shows a second
  layout key on a parameter (F3, section 4).
- **The lookup probe** (section 5) shows where GH2 writes a cluster that stores only a hash: when a carrier comes
  earlier in the same list or in an enclosing list, and nowhere else.
- **Revision** (sections 6 and 7): table revision 3, description revision 4, bundle v5. Under them all eleven hand
  files are read by the expected builder, and what is read agrees with what GH2 reports for each.

## 2. What arrived, against the checklist

Two lines of the note that came with the files were still template text, so this is from the files.

| | Asked for | Found | Different |
|---|---|---|---|
| H7 | in `sub\`, saved first, then a `Listen` with slot A `h2-provider`, slot B `h1-plain`, B active | as asked, saved first | **in the root of `fixtures-hand\`, not in `sub\`** (as the note says): still no `..\` form |
| H7b | as H7, provider chosen before the first save | as asked | in the root, as the note says |
| H8 | a `Shout` that streams; an Image Sampler on `pixel.png`; Data To File and Data From File, one parameter of each edited | Shout `shout-stream` with the stream path; Image Sampler on `pixel.png`; Data To File on `out2.ghdata`, input renamed `InputToFile`; Data From File on `out.ghdata`, output renamed `OutputFromFile` | **streaming is off again**: no `StreamData` key is stored, GH2 reports `StreamData = False`, and no `shout-stream.txt` exists (as the note says) |
| H9 | a cluster with inputs and an output, copied beside itself, one input edited, a wire hidden if possible | a cluster of one Addition with one input and one output, and its pasted copy; the copy's input renamed `ClusterInputRenamed` | no hidden wire is stored |

**N1, with the owner's answers.** The relative form a top-level `Listen` stores:

| File | Order, as the owner states it | Stored relative form | Leads to the provider from the file's own folder |
|---|---|---|---|
| `h2-consumer` | provider chosen before the first save | `.\fixtures-hand\h2-provider.ghz` | no |
| `h3-consumer-up` | saved first, then chosen | `.\fixtures-hand\…` (both slots) | no |
| `h7-consumer-sub` | saved first, then chosen | `.\fixtures-hand\…` (both slots) | no |
| `h7b-pick-first` | chosen before the first save | `.\h2-provider.ghz`, `.\h1-plain.ghz` | **yes** |

The absolute form is right in all four. Neither H2 nor H3 was ever saved one folder up (the owner). So the editor
itself writes a relative form that leads nowhere. Three of the four fit one reading — chosen while the document
already has a path, the form comes out one folder too high; chosen before the first save, it is written right at
the save — and `h2-consumer` does not fit the order stated for it. Why is not shown. For step 4a it is enough:
**a stored relative form that does not exist is an ordinary state of an editor-saved top-level `Listen`**
(`tools\listen_paths.py`).

## 3. Editor against interface (P-13, batch 2)

`p13_editor` cases h7, h8, h9; `editor-vs-interface-batch2.json`. As in batch 1: with every content flag, nothing is
only in the hand file (4 of 4); a second interface save changes nothing (12 of 12); GH2 reports the same document for
the hand file and its interface save. One more observation: for `h7b` the interface save rewrites the `Listen`'s
`Nomen.Info` text from the absolute path to `.\h1-plain.ghz`. The owner's folder was hashed before and after each
case: unchanged.

## 4. The two refusals under table revision 2

- **F1 again — `h8-stream-image`:** the output parameter of Data From File has a bag with `Attr.Bounds`. Two
  editor-made witnesses now; 253 interface-made ones have no bag.
- **F3 — `h9-cluster-siblings`:** the pasted copy's input and output parameters store `Attr.Pivot` (two Float32)
  beside `Attr.Bounds` and `__cluster`; the original's do not. The row listed `Attr.Bounds`, `__cluster` and the loop
  key only. This is the risk `hand-batch-2.md` named (S3, S4), on the first try.
- **What a rename does:** three parameters were renamed (`UserName` is stored); none got a stamp on its bag. The
  `ModifiedBy` / `ModifiedAt` keys that 859 parameters of McNeel's shipped files carry were not produced by a rename
  in 9.1.
- **The image sampler's row holds** for its first editor-made witness (`ImageUri`, `Attr.Size`, `Attr.Bounds`,
  `Attr.Pivot`, `CreatedBy`, `CreatedAt`: all listed).
- **`h9` is also the first editor-made cluster copied beside itself:** same hash, no stored document — C-3's
  same-list form.

## 5. Where GH2 looks for a carrier (probe P-15)

Seven documents built through GH2's interface with clusters sharing one inner document in different places; each
saved by GH2, opened again by GH2, saved again. Probe `step1a\probes\p15_lookup.py`; files `out\p15\`; what each file
stores, read with McNeel's library: `cluster-lookup-probe.json`.

| Arrangement | What GH2 stored |
|---|---|
| top list, then inside a later cluster | one document; the inner cluster stores the hash only (the form of `h4-clusters`) |
| top list twice, then inside a later cluster | one document; two hash-only clusters, one in the same list, one in the enclosing list |
| top list, then two clusters deep | one document; the hash-only cluster is two lists down |
| inside a cluster first, then the top list (two ways of making it) | **two** documents under one hash: the top cluster carries its own |
| inside two different top-level clusters | **two** documents under one hash |
| two clusters built apart from equal content | two documents, two hashes |

- In all seven, GH2 gave every sharing cluster the same inner objects on reopening; a cluster that does not share
  got others (control); the second save kept the arrangement.
- So GH2 writes a hash-only cluster exactly when a carrier is **earlier in the same list or in an enclosing list**,
  and stores the document again otherwise.
- Across corpus v3: 4 hash-only clusters in 433 files with a cluster (3 same list, 1 enclosing); no hash carried
  twice in one file.
- **Not measured:** what GH2's own reading does with a reference to a carrier it would not have written one for
  (later, deeper, another branch). GH2 writes no such file, and no made file is given to GH2.

## 6. The revision

**Table revision 3** (`tools\table_v3.py`; 14 additions, all on parameter bags): the bag on Data From File's output
(optional) with `Attr.Bounds`; `Attr.Pivot`, `ModifiedBy`, `ModifiedAt`, optional, on the parameters of Data To File,
Data From File and Cluster.

- **Rule E-2 is mine**, written after the owner's instruction to settle the parameter bags in one revision. By
  witness alone the table would gain 4 entries; E-2 adds 10 more, so that the next edited parameter is not the next
  refusal.
- **Shown at these positions:** `Attr.Bounds` on all four, `Attr.Pivot` on a cluster's inputs and outputs.
- **Shown only on parameters of other types, in shipped files:** `ModifiedBy`, `ModifiedAt`. No 9.1 file shows them
  on a parameter.
- **Still refused:** `__hiddenWires`, `DefaultOutput` and every other key, because what they do is not known.

**Description revision 4:**

- **§7, the carriers in scope.** A bound cluster looks in its own list and in every enclosing list, earlier objects
  only (C-3). A second carrier under a hash that is in scope is refused (C-4). A document counts at the depth it is
  **used**, not only where it is stored (C-5). Everything GH2 does not write stays refused.
- **§5.** `{field}` in a cause holds at most 512 bytes of the file's text. The longest refusal was 25 MB.
- **Waiting slips settled:** V4-1, V4-2, V4-3, V4-4, V4-5, V4-6, V4-8, and the two wording faults F2 had shown.
  **Left open:** V2-13 (no file tells the readings apart) and V4-7 (the limits' own margin).

**Cases:** 185 negatives, 54 to be read. One negative is withdrawn — `reference-across-lists`, whose file revision 4
reads; it returns as `reference-enclosing-earlier`.

**Checked before freezing** (ledger, "V5, checks before freezing"):

- Against corpus v3 exactly four dispositions change: `h4`, `h5`, `h8`, `h9`, from refused to read. 3,903 expected
  outputs differ in the table revision only.
- All 11 hand files against GH2's report: 0 differences (16 documents, 45 objects, 5 clusters).
- All 14 lookup files: each of 46 clusters is bound to the document holding exactly the objects GH2 gave it; one
  altered binding gives 1 difference.
- Nine cases are answered differently by the builder as it was before the change.

**Bundle v5:** `bundle\v5\`, revision `e7a3c118d7ee790a5fcf2005d7ea4c6d931d0dca6ad66da9179181b28f5715c6`; 1,977
fixtures (two hand files and six lookup files among them), 141 negatives, 33 cases to be read. One fault of mine in
it: its change list names 8 new cases and the bundle carries 13; both sessions were told.

## 7. Acceptance of bundle v5

Both sessions brought their readers to v5, test first, in their own folders only. Their test counts, run again by
me: R1 2,559 with the bundle and 334 without; R2 4,831 and 456 (`out\v5-own-tests.log`). On the owner's word of
2026-11-24 the v5 work is committed locally as `e289652f` on `feat/gh2-reader` (not pushed, no pull request, not
merged); it holds exactly the files the run below ran.

`accept.py run --tag v5 --corpus-version 4` over every set and every made case, then `evaluate`:
`acceptance-v5.json`.

- **8,160 runs per reader, 4,185 units, 33,439 comparisons, 0 failures.**
- **All eleven hand files are read** by both readers, with the expected bytes, McNeel's tree, and what GH2 reports
  for each (0 differences). Nine of the eleven had never been given to the reader sessions.
- **All fourteen lookup files are read**, and each of their 46 clusters is bound to the document holding the objects
  GH2 gave it, in both readers. Eight of the fourteen were held out.
- **All 185 negatives are refused** by both with the fixed code (44 held out), and all 54 cases to be read are read
  (21 held out). The used-depth rule, the cross-list reference count and the "carrier itself" case are among the
  held-out ones.
- Largest peak 74 MB (R1) and 79 MB (R2); longest run 1.1 s. One altered output byte gives 2 failures; one altered
  expected value gives 2.

**What the sessions found in v5** (`reader-assumptions.md`, V5-1 to V5-7):

- **One wrong sentence of mine** at the end of §7: an enclosing carrier's document path is said to be shorter than
  the object's own; in `h4-clusters` it is as long. Wording; both readers and the expected results are right.
- **Two silences**, read the same way by both: a traversed path below a traversed path (not valid); `{field}` is
  cut also when the long name comes from the table.
- **R1's arithmetic for the expanded counts** had assumed a bound object sits in its carrier's list. My change list
  had said the counts needed no new rule; they needed a change in R1 all the same. Both readers now agree with the
  expected results on every file.

**One defect of my own tool, found by a check added after the run:** for an unlisted key whose value is a child node
the expected builder named the key in the cause; the description says the child is named, and both readers did
that. It had been so since bundle v1 and no check compared a negative's cause with the builder's. Fixed; no expected
output changed. Each reader's refusal for the 70 negatives of phases 8 to 10 now equals the builder's byte for byte
(`tools\check_negative_causes.py`).

## 7a. Astra's review of v5 (round 11, read-only)

`review\astra-round11-review.md`. Its verdict: the acceptance of v5 holds; it found no undercount in the expanded
counts and no disagreement between the readers on the cluster rule. Ten findings, each checked before anything
changed (ledger, "ASTRA ROUND 11"):

- **Three faults in my checking tools, fixed.** The lookup check could not tell two stored copies of a document
  apart; it now also checks each cluster against the file itself, and the exchange Astra made fails it. The expected
  builder did not count a carrier as the first reference when the limit is 0. The hand-file check skipped a file
  without GH2's record. No expected output changed, and acceptance evaluates the same: 0 failures.
- **One claim was wider than its evidence, and is now measured.** No probe file had a hash-only cluster with two
  carriers of its hash. In a new arrangement — a deep carrier, then a top-level carrier, then a sharing cluster inside
  a third top-level cluster — GH2 stored the hash only in the third, as the rule predicts. Ten arrangements in all;
  the second save of each was reopened too and GH2 reports the same. GH2's interface refuses a cluster that would
  hold the document it sits in ("Cyclical dependencies between documents are not allowed").
- **For the next revision, no result affected:** the readers differ on one table file nobody writes (a path grammar
  `cli.md` does not state); R1 builds a long name whole before cutting it; one cause text is inexact for one case; two
  more errors in the bundle's change list; one sentence of §0 does not mention rule E-2.
- **For step 4a:** H5 reads and writes the same file; a stream path can be stored with streaming off; the hand-file
  comparison did not trace which provider GH2 read.
- **Rule E-2:** "defensible as an explicit extrapolation"; the table checks a layout key's type, not its length.

No bundle v6 was made: nothing found changes a result for a file GH2 wrote or for a case.

## 8. What is established, and what is not

- **Established (two readers, files fixed beforehand):** on eleven editor-made files the v4 readers did what the v4
  contract says, seven read and four refused.
- **Established (variation, ten arrangements, GH2's own writing and reading, both saves reopened):** where GH2
  writes a hash-only cluster. One of the ten has two carriers of the hash and a reference; the others have one
  candidate carrier.
- **Not established:** that the table is complete for editor-made files. Eleven files found three gaps; rule E-2
  closes the kind of gap they showed, not every kind.
- **Not witnessed from the editor, after two tries each:** a `Shout` that streams; a relative form with `..\`.
  Also not witnessed: a hidden wire; a stamp on a parameter.
- **Not known:** why the editor writes the relative form of N1; what GH2 does with a reference it would not write.
