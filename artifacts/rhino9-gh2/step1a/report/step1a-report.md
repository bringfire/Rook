# Step 1a — format probes and fixtures: report (2026-11-23, corrected after Astra's round 8)

Plan: `docs\superpowers\plans\2026-11-22-rhino9-gh2-step1a-probes-and-fixtures.md`. Design: revision 3 of
`docs\superpowers\specs\2026-11-22-rhino9-gh2-foundation-design.md`. Every case record: `cases.md` (125 records). Every
ruling made while executing: `..\progress.md`.

**Review.** Astra read the first version of this report (`artifacts\rhino9-gh2\review\astra-round8-review.md`)
and judged it fit to plan step 3 from after corrections; its claims were checked against the records
(`astra-round8-check.out.txt`) and held. This version carries those corrections: narrower wording in sections
2, 3, 5 and 6; one tool defect fixed (the oracle described a binary archive entry by a decoded text view —
now by its raw bytes, with a test, and the affected dumps re-made); one case added (a relative-only path
inside a cluster, with a matched control). Astra has not read this corrected version.

**What step 1a did and did not do.** It gathered evidence for step 3. **It did not qualify any mechanism for
admission (step 4a).**

## 1. Scope

- **Build and plug-ins.** Rhino 9.1.26315.13001; Grasshopper2 with 15 plug-ins and 1,561 types, all shipped in
  the Rhino 9 install and signed by McNeel; plug-in set hash `27927a39…`, identical in the three Rhino
  processes used (pids 185800, 126796, 218996). No third-party GH2 plug-in. Every result is limited to this.
- **How documents were opened.** GH2's `DocumentIO.Open` through its interface, not shown in the editor, with
  `trackFiles`, `reportErrors`, `retainRoot`, `resolvePlugins` all off unless a row says otherwise.
- **Solves.** Started by the probe and waited for. One exception to "ran to completion": the "Data From File"
  solve task reported the phase Cancelled while the component's output then showed the value. Cancelled and
  superseded solves as a subject, and edits by someone else, are step 1b's.
- **The file trace was never available.** The elevated line was not started. So **no result says which file
  the Rhino process opened, or when a file was read**. What is established rests on: logs written by the
  separate processes that held files or tried to change them; the value a consumer received (every provider
  publishes a different number), which shows whose **content contributed**; lines a provider's own script
  writes, which show that the script **ran**; GH2's solution events; folder listings; a loopback listener's
  log; McNeel's reading library as the oracle; and a watchdog's window log (polled every 250 ms).
- **The owner's hand-saved files had not arrived.** P-13 is not measured.
- **Replay.** 39 cases were run again in another Rhino process on fresh files, and their recorded answers and
  outcomes match. That is a comparison of each record's answer text — not of every observation, the order
  of events, or the scripts' versions: probe and helper scripts changed between the two runs of the holding
  cases (the second run gave every held case its own fresh unheld control). 24 cases ran in one process only,
  among them the fixtures, the pairs, the census, the manifest batches, the solve-time location cases, the
  cycle, P-3's moved cases, P-5's two open-flag variants, P-7's undo and satisfied-manifest cases, and P-11's
  edit case. P-5's first-solve sequence ran cold twice; no separately labelled warm sequence was run.
- **Controls that do not test what their label says** (found in review; the records are as they are): P-8
  `shout-stream`'s control is always true; the two P-1 batch cases point at the separate injected-mismatch
  case instead of checking anything themselves; P-9's control checks only that the file opened; P-11's
  one-cluster control would pass under either explanation; the P-6 solve controls check that the change
  succeeded, not when (the saved timestamps do show it happened while the gate script was waiting). The image
  listener's token check was misconfigured, so the evidence there is the logged request for the exact address.
- **Not run:** Task 2 (trace calibration, network baseline); Task 7 Steps 5, 6 and 11; `opened-by-hand`;
  `live-vs-file-complete`; the shared-scope cases; memory measurement for shared inner documents; the
  junction swap before the open.

## 2. What is now established, probe by probe

**P-0 — starting state.** Before GH2's library load: 0 types registered. After: 15 plug-ins, 1,561 types,
47 obsolete, no duplicate type ids, none from outside the install. The load took about 1.7 s. Rook answered
12 s, 3.7 s and 3.2 s after process start in the three cold starts. *Not established:* what a library load
brings in when a third-party plug-in is present.

**P-1 — fixtures.** 63 positive fixtures with records, plus one file made for the manifest cases (112 files in all), written through GH2's interface; each recorded fixture has what was set
and what GH2 reports after reopening; the comparison was shown to report an injected mismatch. Two set values
did not survive: a path set with the absolute form only is **stored with both forms** (GH2 adds the relative
one), and `Shout`'s backup setting defaults to on. The 231 shipped examples were surveyed in place and all
read by the oracle. *Not established:* editor-saved files (P-13).

**P-2 — the container, by variation.** 28 pairs, each one document saved twice before and twice after one
change. Between unchanged saves only the 25-byte `version` entry differs — **except** with the Canvas content
flag, where two parameters' keyed values also differ between unchanged saves. One changed custom value
changes one stored item; a slider value is stored in two items; a wire is stored at both ends; a rename
changes two items; a `Listen` gaining a slot adds one item. Archive entries seen: `version`,
`Document.root`, `Requirements.root`, `canvas.png` (Canvas flag; an 11,518-byte PNG in the pair), and in
shipped files `Plugins.txt` (2 files) and `Notes.txt` (3 files — **not in ledger C30**). Value types seen
across 343 files: Boolean, Byte, Integer32, DateTime64, Guid128, Float32, Float64, Decimal96, Complex128,
Version, String, FilePath and arrays of several. **Seen nowhere:** UInteger32, Integer64, UInteger64,
BigInteger, Serializable. **No shipped example holds a path-typed item.**

**P-3 — which provider's content arrives.** With both forms stored and pointing at different existing files,
the consumer received the **relative form's target's** value; with only one existing, that one's; with
neither, the Listen reported "No shouting object which matches the '…' pattern could be found." After the
consumer moved, it received the absolute target's value — unless a different file sat where the relative
form then landed, whose value it received instead. A relative-only path at top level gave the value of the
provider beside the consumer **file**, not of the one in the current directory. **Inside a cluster** (one
fixture, one level deep) the inner Listen with a relative-only path reported no match and received nothing,
while the same cluster with a two-form path received its value (matched control); the inner document has no
path. A constructor-built document with a relative-only path likewise received nothing. A file appearing at
an empty higher-preference place raised no event in an open consumer for eight seconds; after the Listen was
expired and solved, and after a reopen with a solve, the consumer had the new file's value. *Not
established:* **when** a path is resolved or a file read. Changes made to a provider, a folder or a junction
after the consumer was opened did take effect in the solve that followed (P-6), which shows the choice was
not fixed at open — no more than that.

**P-4 — chains.** A chain of three resolves transitively, innermost first. In the provider, a script wired
to nothing **also ran** when only the consumer was solved (and was shown to run in a direct solve) — so what
runs is not limited to the branch feeding the named `Shout`. A provider whose script throws leaves the
consumer's Listen holding missing data with no message; the solve reports Completed. A two-file cycle
returned in about a second with the error "Cyclical Dependency".

**P-5 — when provider code runs.** After opening a consumer — provider present or missing, `trackFiles` or
`resolvePlugins` on — no provider script had run and no solution event was seen in six seconds (the observer
subscribed after `Open` returned, so this does not qualify a "repair open"). The first solve ran the
provider's scripts. A second solve with nothing changed raised only "about to start"; no script ran. With
the Listen expired a solution ran but the provider's scripts did **not** run again. **When an existing
provider that the open consumer had already solved against was overwritten on disk, and nothing was asked of
GH2, a new solution of the consumer started about a millisecond after the copy began; its value changed and
the replacement's script ran** (both runs; control: six quiet seconds with no change, no event). Creating a
file at a previously empty place did not do this. In the case that replaced the provider and then asked for
a solve, two solutions ran and the requested task returned while the server was still running, so that
case's final value cannot be assigned to the request alone. *Not established:* whether an open, or anything
else, opens the provider **file** without solving it.

**P-6 — holding.** GH2's ordinary open succeeded on the tested file while another process held it against
write, delete and rename (and against delete only); it failed when reading was denied. Under that hold a
rewrite, delete and rename by a third process each failed, before an open and while a solve was in flight —
the attempt is timestamped between the gate provider's "waiting" and "released" lines — and the consumer
then had the original value. Unheld, each change succeeded at the same point; the consumer then had the
rewritten provider's value and that provider's script had run. A handle on a folder stopped its rename. A
handle on a junction **itself** stopped it being re-pointed; a handle on the folder it pointed at did
**not**. A file created at an empty higher-preference place while the gate waited was used, with the parent
folder held with or without write sharing. With a `Shout`'s stream target held, the solve reported Completed
with no message and the file kept its seeded content. *Limits:* one layout; the barrier places the attempt
inside the gate script's run, it does not order the other provider's file open or path lookup; no case holds
a whole chain of names from inspection to settlement; the junction swap before the open was not run.

**P-7 — the other way in.** `Document(IReader)` over the bytes of `Document.root` gives the same objects,
wires and settings as the ordinary open for three fixtures; undo and redo work (one process); a consumer
built this way reached its provider. It needs no file. It has **no path** whatever hint is given; and it is
handed only `Document.root`, so **the manifest never reaches it**.

**P-8 — declared and derived locations.** `Listen` stores up to four path-typed items and an active-slot
number. **`Shout` streaming, "Data To File", "Data From File" and the image sampler keep their locations as
plain strings in the object's keyed bag**, not as path-typed items. On a solve: the streaming `Shout` wrote
its target on each of two solves; with backup on, after a second document session the earlier content was
under `GH2 Data Backup\<name>(<date time>)<ext>` beside the target (two solves in one session made no
backup; moved or copied is not distinguished) — and **with a junction at that place the file was outside the
simulated trusted folder**. "Data To File" wrote its target; between opening and closing that document the
`GrasshopperPlugin` assembly (Grasshopper 1's Rhino plug-in) appeared in the process. "Data From File" then
output the stored value. The image sampler accepted and stored an `http://127.0.0.1` address and the
loopback listener logged one request for exactly that address. *Not established:* the stored items of the
five path-as-input components; any type's full field list.

**P-9 — manifests.** Through the interface open, every manifest form **opened**: current, none, the older
`Plugins.txt` form, both forms agreeing, both conflicting, a manifest naming unused plug-ins, a manifest
lacking used ones, and a manifest naming a plug-in that is not installed — nine files with `resolvePlugins`
off, the same nine with it on, and five of them with `reportErrors` on as well (23 opens). All calls
returned and the watchdog saw no new visible window at its 250 ms polling (it was shown to see a modal dialog
raised from inside Rhino and to end the blocked process). Object counts and type names matched what each
file stores, **with one exception**: the shipped `ThicknessDisplay.ghz` stores a `LoftFromCurves` whose type
id the catalogue lists as obsolete, and the live document held a placeholder in its place. *Limits:* the
unmet-requirement file holds no **object** of the missing plug-in (that needs a third-party plug-in, 1b);
the editor's own open was not exercised; this shows neither that GH2 ignores manifests nor that no transient
window can appear.

**P-10 — names.** Matching is case-insensitive; surrounding spaces and a decomposed Unicode form do not
match ("Misnamed Dependency"); the `Shout`'s instance id matches, with or without braces; `*` and `?` are
wildcards; a name or wildcard matching several `Shout`s in the tested provider **received all of their
values** — `*` received every value the provider publishes. An empty name: "A listener without a name is
deaf." One selector can therefore match several `Shout`s; nothing here shows a stable merge order.

**P-11 — shared inner documents.** Two clusters sharing an inner document store it once; the second refers to
it by `InnerDocumentHash`. After opening, 1, 2 and 8 clusters sharing one stored inner document had 1, 2 and
8 **distinct live inner documents** (different identities, not the same object), each cluster reporting an
entangled count of n. After a direct rename inside one of two, the other was unchanged and the group split.
*Not measured:* lookup scope, unresolved and ambiguous references, nesting, when the documents are
allocated, memory.

**P-12 — the oracle.** A .NET 8 program using McNeel's reading library from the Rhino 9 install, never
copied, read all 112 generated files, all 112 pair files, all 1,561 census files and all 231 shipped
examples. It never deserialises a stored object. Entries that are not node trees are described by the length
and hash of their raw bytes. Dumps are kept apart under `oracle-out\`.

**P-13 — editor against interface.** Not measured: waiting for the owner's six files. One lead from the
shipped examples: editor-saved objects carry keyed-bag keys `CreatedAt`, `CreatedBy`, `ModifiedAt`,
`ModifiedBy` that interface-saved ones do not.

**P-14 — the live document against its file.** After a `Listen`'s path is changed through the interface and
not saved, the live document shows the new path, the file is byte-identical, the solve gives the new
provider's value, and **`Document.Modified` stays false**. A `Listen` two clusters deep is reachable only
through each cluster's inner document. A document reports its own path correctly (opened through the
interface). Deleting a `Listen` started no solve; **after the undo that restores it a solution started about
1.7 ms later**, before the probe's first live read. Changing a slider started a solve by itself; with
`SolutionServer.EnableSolutions` off, no solve started in a three-second interval on that one document, the
new value was readable live, nothing started on release, and an explicit solve then ran. That switch is
**static: one for every GH2 document in the process**. Not tested under it: work already queued, an undo,
a second document. (The probe set it back to true, not to its earlier value.)

## 3. Stop conditions

| | Result | Basis |
|---|---|---|
| **SC-1** GH2 cannot open a held file | **Not hit, for an ordinary open of the tested file** held against write, delete and rename. Provisional: other open flags and the editor's open were not tested. | P-6 |
| **SC-2** inputs cannot be held through a solve | **Not hit for the tested operations** on existing files, a folder and a junction's own link, in one layout. **Hit for empty places**: neither kind of handle on the parent kept one empty, so a solve with one has to be refused (A-5 as written). Not shown: a whole chain of names held from inspection to settlement. | P-6 |
| **SC-3** a way of bringing something in that is not in the table | **Leads** [STATIC]: seven catalogue types outside the F-6 inventory call file, network or process functions (EmapShader, Figurine, Vehicle, RoadGraph, OEISLookup, EncryptText, AiComponent). Live: one name can match several `Shout`s; an overwritten provider brings new code into an open consumer with nobody asking. | P-8, P-10, P-5 |
| **SC-4** a measurement could not be made | Which file Rhino opened and when (no trace) → "repair open" stays unqualified, and providers actually used stay "unknown" in a receipt. Editor-saved files. Objects of a missing plug-in. Lookup scope of shared inner documents. | 1 |
| **SC-5** an edit's result cannot be admitted before its solve | A slider edit on one document could be inspected before any solve of it, under a process-wide switch, for one interval. An undo that restored a dependency was followed by a solve within 2 ms; **not tested under the switch**. Other edit kinds not tested. Until 4a shows it can coordinate a process-wide pause and account for work already running, those edit classes stay refused (A-2, C-5b). | P-14 |

What step 4a's design now has to decide that revision 3 did not foresee:
- **Whether a document Rook opened and solved may stay open** once its holds are released: an overwritten
  provider then runs in it unasked, and the receipt of the earlier admission does not cover that run. This
  sits under limit L-2, and is larger than "the user moved a slider".
- **A rule for overlapping solutions** — one started by GH2's own reaction to a file change and one a route
  asked for — before any hold is released.
- **Derived write places** (the `Shout` backup folder): a stable, held destination, or the effect refused.
  Checking the place beforehand is not enough if a name can change before use.
- **Junctions**: the hold has to be on the link itself.
- **A policy for stored type ids that are in the catalogue but come up as placeholders**, beside the one for
  manifests that disagree with the objects. Nothing here supports relying on GH2 to stop or warn.
- **Held outputs are skipped silently**: a hold changes the result without any message.
- **Live inspection** has to walk into every cluster's inner document; the file and the `Modified` flag do
  not say what an open document will read.
- **Shared inner documents** multiply on open: budget by expanded occurrences (design X-2).
- **The only switch found for holding solves off is process-wide.**

## 4. The three classes of test file

`test-file-classes.json`. **Positive:** 63 recorded generated fixtures (112 generated files in all) + 28 pairs (112 files) + 1,561
census files, plus the 231 shipped examples read in place. **Negative:** 5 files under `fixtures\negative\`
(four by copying whole archive entries between generated files, one by adding a manifest node with GH2's IO
library), each with `made.json`. No file was made by editing bytes inside an entry; container-level and
node-level negatives for the readers are step 3's. **Unsupported** (no positive witness): a stored
absolute-only path item; value types UInteger32, Integer64, UInteger64, BigInteger, Serializable; format
version 1 and the `Plugins.txt` manifest from this build's writer (shipped witnesses exist); a shared inner
document reference that is unresolved, ambiguous, or scoped. Step 3 supports a form only where a witness
exists.

## 5. The examined-types table and the A-3 question

`examined-types-table.v0.json`: 1,561 rows — 5 known location types, 5 path-as-input, 5 script types, 1,546
unexamined. **No row is closed.** Field lists are what was seen stored, with how often. Detail and limits:
`census-summary.md`. In short:

- The shipped definitions use 411 distinct types. With the table as the design writes it, the type-coverage
  part of A-3 alone would refuse **all 231**. All 411 types would have to be examined to clear them all. For
  half of them: 251 types in order of how widely each is used, or about 164 if the cheapest definitions are
  taken first — neither is a proven minimum.
- A default instance reveals a location in **none** of the ten known location types, and three of them have
  the same stored shape as an ordinary component. Stored shape cannot stand in for examination.
- **Sensitivity only:** if the 1,387 types for which this step's screen found no storage route could be
  covered by one sound argument — which 1a does not provide — then, counting `Listen`, `Shout` and the
  other known types as already examined, **74 further types** would have to be examined one by one before
  this type-coverage calculation refused none of the 231 (18 further for half). That says nothing about
  what else admission would refuse them for.
- What one examination costs is not measured: no type was taken through every setting.

## 6. Corrections to the design's section 11

| Design claim | Now |
|---|---|
| "Solving a consumer ran a script in its provider" (one test) | Seen in every provider case; a script wired to nothing also ran; and after an existing provider was overwritten the open consumer solved again unasked. |
| "The consumer's bytes hold the provider's paths, slot and active-slot setting" (one file) | Confirmed for all four slots and all five active-slot settings: `Dependency[0..3]`, `DependencyIndex` −1..3. An absolute-only value cannot be stored through the interface. |
| "GH2 prefers an existing relative path, then an existing absolute" (documentation) | The values received agree with it; additions for moves, a cluster and a pathless document in P-3. |
| The declared-location inventory of F-6 | Storage places confirmed, but **four of the five are keyed-bag strings, not path-typed items**. Seven further types are leads. |
| "Data From File reaches GH1 interop, which loads the GH1 plug-in" (reported, not re-checked) | The `GrasshopperPlugin` assembly appeared while a "Data To File" document was opened, solved and closed. Which step loaded it is not isolated. |
| "With backup on, a solve moves the existing file into a backup folder" (static) | The earlier content appeared in the backup folder after a new document session, not after a second solve in one session; a junction at that place was followed. |
| "GH2's own handling of an unmet requirement can raise a dialog" (static) | Not seen in 23 interface opens. The editor's open, and a file with objects of a missing plug-in, were not tested. |
| "GH2 can also build a document from a reader" — whether it behaves as an open: unknown | It does for the things compared, except: no path, no manifest. |
| "231 shipped examples: … two with the older manifest; none with neither" | Also: three carry a `Notes.txt` entry. |
| "17 value types" | 12 seen in files, plus arrays; 5 seen nowhere. |
| "Whether a solve can be held off while an edit is applied" (not established) | Seen once, for one edit kind on one document, with a process-wide switch. |
| "Whether GH2 offers any way to see which providers a solve used" (not established) | Still not established; not looked for in 1a. |

## 7. What can be planned from this, and what cannot

**Step 3 (format description, table, readers) can be planned** on: the fixtures and pairs; the entry names;
the value types that occur; the storage facts for `Listen`, the keyed bag, wires, names and clusters; one
selector matching several `Shout`s; shared inner documents budgeted by expanded occurrences; the unsupported
list. No new live measurement is needed to plan it. It supports a form only with a witness, keeps every type
row open until examined, and needs the owner's files for editor-saved forms.

**Step 4a's design has to wait for, or decide without:** the file trace (whether an open reads a provider;
needed for "repair open"; providers actually used); step 1b (cancelled and superseded solves, edits by
others, a third-party plug-in, objects of a missing plug-in, the editor's open and its dialogs, undo under a
pause); and the owner's decisions on the points listed in section 3 and on A-3.

**Waiting on the owner:** the elevated trace line; the six hand-saved files; O-1 (execution routes), O-2
(which definitions first), O-3 (licence position); and the A-3 question as put in `census-summary.md`.
