# The owner's hand-saved files — step 3, Task 15

Date: 2026-11-23. Rhino 9.1.26315.13001 (the owner's stated version, the build the table and the corpus were made
with, and the build of the Rhino 9 process used here, pid 186824). Readers: commit `73b184be` on `feat/gh2-reader`.
Contracts: table revision 2, bundle v4. Nothing was changed in the readers, the table, the description or the bundle.

## 1. Result

- **Seven archives arrived** (H2 is two files). Their expected results were fixed before either reader was run on
  them (`corpus\corpus.v2.json`, `hand_fixed_utc`).
- **Five are read** by both readers: `h1-plain`, `h2-consumer`, `h2-provider`, `h3-consumer-up`, `h6-ünïcödé 名前`.
  Each reader's inspection result is the expected one byte for byte, its tree is McNeel's canonical tree, and what it
  declares (objects, Listen slots, the Shout's settings) is what GH2 reports for the opened file.
- **Two are refused** by both readers, with exactly the refusal fixed beforehand: `h4-clusters` and `h5-files`.
  Each has one cause (section 4). Neither is a fault of a reader: one is a field the table does not list, the other
  a form the description lists as unsupported because no file had shown it.
- **Editor against interface:** saved through the interface with every content flag on, a document holds every named
  item the editor's file holds. A second save changes nothing (section 3).
- **Second acceptance run on corpus v2:** see section 6.

## 2. What arrived, against the checklist

The notes line of the hand-over message was left as its template text, so the differences below are what the files
themselves show.

| | Asked for | Found | Different |
|---|---|---|---|
| H1 | slider, components, panel; moved, renamed, undo and redo | 2 sliders (both named `MySlider`), Addition, panel; an undo history | — |
| H2 | provider with a `Shout` named `Spacing`; consumer with a `Listen` pointed at it | as asked; slot A, active | the stored relative form is `.\fixtures-hand\h2-provider.ghz` (see N1) |
| H3 | in `sub\`, with `..\h2-provider.ghz` in slot A and another file in slot B, B active | slot A the provider, slot B `h1-plain.ghz`, B active | **the file is in the root, not in `sub\`**: no `..\` form is shown. Same relative form as H2 (N1) |
| H4 | a cluster; a copy beside it; a cluster in a cluster; a `Listen` in a cluster pointed at a file if possible | `Cluster-2` (2 sliders, Addition); `Cluster-1` holding a copy of `Cluster-2`, a panel and a `Listen` pointed at `h2-provider.ghz` | **no copy beside the cluster at the top level**: the copy is inside `Cluster-1`. The `Listen` inside a cluster is there |
| H5 | a `Shout` with streaming on, writing a text file; Data To File; Data From File | a `Shout` with the stream path `shout-stream.txt`; Data To File on `out.ghdata`; Data From File with `out.ghdata` in slot A | **streaming is off**: GH2 reports `StreamData = False`, and there is no `shout-stream.txt` in the folder |
| H6 | accented and non-Latin folder and file names; a component and a group renamed the same way; a script | group and slider named `äö ünïcödé 名前`; a Python 3 script component | — |

Also in the folder: `out.ghdata` (195 bytes), the file H5's two components name. It is not a `.ghz` and is not in the
corpus.

**N1 — the relative form in H2 and H3.** Both top-level `Listen`s store the absolute path of the provider and the
relative form `.\fixtures-hand\h2-provider.ghz`. From the files' own folder that form leads to
`fixtures-hand\fixtures-hand\h2-provider.ghz`, which does not exist; the absolute form is right. GH2's own factory
gives this form for a consumer one folder up, or when it is handed the folder itself in place of the consumer file
(`p13_editor.pathless-relative`); for a consumer in the same folder it gives `.\h2-provider.ghz`, which is what the
`Listen` inside H4's cluster stores; for a document with no path it gives no relative form at all. The files cannot
say which of the two happened. If H2 and H3 were never saved one folder up, this is how the editor's file chooser
writes the relative form of a top-level `Listen`, and step 4's prediction of which file GH2 opens has to expect it.

## 3. Editor against interface (step 1a's P-13)

Method: a byte copy of the hand folder; each file opened with GH2's ordinary open (not shown in the editor) and
saved (I1); I1 opened and saved again (I2); for three sets of content flags — the generator's default (73), `Small`
(713) and `All` (1021). 42 saves, all written. The owner's folder was hashed before and after every case: unchanged.
Compared by named item with McNeel's reading library; keyed bags by key. Records: `step1a\out\run-20261123T233524Z-pid186824\p13_editor.*.json`;
comparison: `report\editor-vs-interface.json`.

| Finding | Evidence |
|---|---|
| **P1. The editor writes nothing the interface cannot write.** With `All`, no entry, node, item or keyed-bag key is only in the hand file, in any of the seven | "only in hand": 0 of 7 |
| **P2. The editor saves with more than the generator's default flags.** Beyond the default, each hand file has the entry `canvas.png`, the node `Undo` under `Document`, and in five of seven the items `ProjectionPoint` and `ProjectionZoom` | 130 to 518 named items per file, all under those four |
| **P3. `ProjectionPoint` and `ProjectionZoom` are not always written by the editor.** H5 and H6 lack them; the interface with `All` writes them for every file | only in the interface save for H5, H6 |
| **P4. Opening and saving adds an empty `ByteData` to some undo actions.** 2 to 8 per file at `Undo/node[*]/Record/Actions/i[*]`, an empty byte array where the hand file has no item | only in the interface save, all seven (26 in all, one of them inside H4's `Cluster-1`) |
| **P5. A second save is the same as the first.** I1 and I2 have the same named items and values for every file and flag set | 21 of 21 |
| **P6. For H4 the interface save changes two stored values.** `Cluster-1`'s `InnerDocumentHash`, and the `Nomen.Info` text of the `Listen` inside it: the hand file's text ends with the provider's absolute path, the interface save's with `.\h2-provider.ghz` | H4 only; the nested reference itself is unchanged |
| **P7. GH2 reports the same document for the hand file and for its interface save**, object by object, for all seven (for H4 after replacing run-time document identities by their order) | 21 of 21 |
| **P8. The container is the same.** Same entries in the same order, same compression method and flag bits per entry; `Requirements.root` and `canvas.png` are carried over byte for byte; the `version` entry differs in its last 8 bytes only | all seven |

The comparison can fail: it reports 130 to 518 differences against the default-flag saves, and the check of GH2's
report fails when one reported slot is altered (1 difference, exit 1).

**Stamp keys (rule E-1).** The hand files use these keys on examined types: `Listen` all four; `Shout`
`CreatedBy`/`CreatedAt` twice and `ModifiedBy`/`ModifiedAt` once; `Cluster` `CreatedBy`/`CreatedAt`; Data To File
`CreatedBy`/`CreatedAt`; Data From File all four. Eight of these sixteen had no witness before (`Modified…` on
`Shout`, `Created…` on Data To File, all four on Data From File); the rule allowed them. Files now show 18 of the 24
combinations the rule allows.

## 4. The two refusals

### F1 — `h5-files.ghz`: `examined_field_unexpected`

> object 3 of document  stores a field its type is not known to store: obj/Parameters/out/i[*]/CustomValues (child)

Object 3 is the Data From File component. Its one output parameter has a keyed bag with one key, `Attr.Bounds`
(`Typ` 106, four floats): the parameter's place on the canvas. The table's row lists `obj/Parameters/out/i[*]` with
five children and no `CustomValues`; the row of Data To File does list that bag on its input parameters. No
interface-made file showed it on a Data From File output.

**Class: an unlisted field of an examined type.** By the plan the row gains it with this witness (a new table
revision), or the type leaves the table.

### F2 — `h4-clusters.ghz`: `shared_reference_unresolved`

> object 0 of document /1 refers to an inner document the file does not hold

`Cluster-2` is object 0 of the top-level list and stores its inner document under hash `14e76ccb-…`. `Cluster-1` is
object 1 and stores its own. Inside `Cluster-1`'s document, object 0 is a cluster with the hash `14e76ccb-…` and **no
stored document**: it refers to the document carried by `Cluster-2`, in the **enclosing** list. The description
binds a reference only to a carrier "of the same `Objects` list" (C-3) and names "a binding across `Objects` lists"
in its list of unsupported forms, because no file had shown one.

What GH2 does with it: opened through the interface, the inner cluster has a document of 3 objects with the instance
ids of `Cluster-2`'s three, under a run-time identity of its own. The interface writes the same form back.

**Class: a form with no rule.** By the plan the description gains it and a new bundle follows. Two things in the
present text are also wrong for this file: the cause says the file "does not hold" a document it does hold, and the
unsupported list says GH2 "wrote the carrier first in both witnesses" as if no cross-list witness could exist.

**Not shown by this one file:** where GH2 looks when a reference has no carrier in its own list — only enclosing
lists, or the whole file; whether the carrier must come earlier; which carrier wins when two lists hold the hash.
Step 1a could not measure this ("lookup scope"). The interface can now make such files, because it keeps the form.

## 5. What-if (not a contract change)

With the expected-result builder changed in memory only, and a copy of the table:

| Change tried | File | Result |
|---|---|---|
| a reference may bind to an earlier carrier of an enclosing list | H4 | read: documents ``, `/0` (two references), `/1`; the `Listen` in `/1` declared with both path forms |
| the Data From File row allows the layout bag on an output parameter | H5 | read: the `Shout`'s stream path, Data To File's path, Data From File's slot A |
| neither (control) | H5 | still refused, same cause |

Both what-if results agree with GH2's report (2 files, 15 objects, 3 clusters, 0 differences). So each file has one
obstacle and no second one behind it. Script: `out\p13\whatif.py`; it changes no tool and no contract file.

## 6. Second acceptance run (corpus v2)

`accept.py run --tag corpus-v2 --corpus-version 2 --sets dev,heldout,reserve,hand,cases`, then `evaluate`:
`report\acceptance-corpus-v2.json`, beside the result of bundle v4 (`acceptance-v4.json`, kept as it is). Readers at
commit `73b184be`, unchanged; bundle v4; table revision 2.

- **8,105 runs per reader, 4,153 units, 33,183 comparisons, 0 failures.** That is the run of bundle v4 (8,093 runs,
  4,146 units, 33,125 comparisons) plus the seven hand files (12 runs, 58 comparisons).
- Hand files: 5 read, each reader's `inspect` equal to the expected output and to the other reader's, each `tree`
  equal to McNeel's canonical tree; 2 refused by both with the fixed code, a cause of the code's template, and the
  expected refusal byte for byte.
- Every run ended by itself; largest peak 74 MB (R1) and 78 MB (R2); longest run 1.1 s.
- Shown able to fail on this run: one byte of R2's output altered gives 2 failures.
- Not part of `accept.py`, done beside it (section 1): the readers' output for the five read hand files against
  GH2's report, and the trees of the two refused files against McNeel's.

**What "0 failures" means here:** the readers do what the frozen contract says, on editor-made files too. It does
not mean the contract reads every editor-made file: under it, two of seven are refused.

## 7. What this establishes, and what it does not

- **Established (two readers, unseen files):** on five files made in the GH2 editor, both readers give the result
  fixed beforehand, McNeel's tree, and what GH2 reports. On two they refuse as fixed beforehand.
- **Established (variation with a repeat):** what an editor save holds beyond an interface save, for these seven
  documents (P1 to P8).
- **Not established:** the table's completeness for editor-made files. Seven files found one missing field and one
  unsupported form; more files would likely find more. The examined types these files do not hold at all: the image
  sampler. A `..\` relative form (H3 is not in a subfolder). A `Shout` that streams. A cluster copied beside itself
  in one list, made in the editor.
- **Not established:** what the editor did to produce N1.

## 8. For the owner

- **D1 — start the next revision?** It would be table revision 3 (F1), description revision 4 (F2, with a probe of
  GH2's lookup scope first), bundle v5, both reader sessions, a third acceptance run. The slips already waiting for a
  next revision (`reader-assumptions.md` V2-13, V4-1 to V4-8) would go into it.
- **D2 — N1:** were `h2-consumer.ghz` and `h3-consumer-up.ghz` ever saved one folder up (in `artifacts\rhino9-gh2\`)
  before they were saved in `fixtures-hand\`?
- **D3 — more hand files?** The three things section 2 marks as different (H3 in `sub\`, a streaming `Shout`, a
  cluster copied beside itself) are still unwitnessed from the editor.
