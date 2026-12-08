# Second batch of hand-saved files — before the next revision

Date: 2026-11-24. Owner's decision: **the next revision (table 3, description 4, bundle v5) is not started.** A small
second batch of editor-made files comes first, so that one revision can close what the editor shows. This note holds
what was checked beforehand and the checklist. Nothing in the readers, the table, the description or a bundle changed.

## 1. Checked beforehand: where else could the editor's layout data meet the table

Tool: `tools\survey_layout.py` (reads McNeel's canonical trees of all 3,928 files of corpus v2; writes
`report\layout-bag-survey.json`). Class: BYTES as McNeel's library reads them. It finds exactly one keyed-bag key on
an examined type that the table does not list — F1, in `h5-files.ghz` — which is what the two readers found, and
none in the 3,927 files the readers do not refuse for that reason.

| Finding | Numbers |
|---|---|
| **S1. F1 is the only parameter position of an examined type without a listed bag.** Data To File's input and the cluster's inputs and outputs have one in the table; Data From File's output does not | interface-made files: 253 Data From File outputs, none with a bag. Editor-made: 1, with `Attr.Bounds` |
| **S2. In interface-made files that output is the only parameter anywhere without a bag** | generated and pair files: 2,681 of 2,934 parameters have a bag; the 253 without are all Data From File outputs |
| **S3. In McNeel's own shipped files a parameter's bag holds more than the layout rectangle**: `ModifiedBy` and `ModifiedAt` on 859 parameters, `Attr.Pivot` on 196, `__hiddenWires` on 31, `DefaultOutput` on 12 | 231 shipped files, 3,893 parameters; none of these is on a parameter of an examined type |
| **S4. The table lists none of S3's keys on a parameter of an examined type.** A Data To File input, a Data From File output or a cluster input or output carrying one would be refused `examined_field_unexpected` | table revision 2: `Attr.Bounds` (Data To File); `Attr.Bounds`, `__cluster`, `LoopAccess` / `LoopCycle` (cluster) |
| **S5. The 9.1 editor's files so far show only the rectangle** on their 12 parameters, and none of those parameters was edited by hand. No hand file has a cluster with inputs or outputs | `hand`: 12 of 12 parameters, `Attr.Bounds` only; cluster parameters in hand files: 0 |
| **S6. The image sampler has no editor-made witness at all**, not from the owner and not in the shipped files | interface-made: 266; shipped: 0; hand: 0 |

Not established: what makes the editor write `ModifiedBy` / `ModifiedAt`, `Attr.Pivot` or `__hiddenWires` on a
parameter (the shipped files may come from older builds), and whether the 9.1 editor writes them on a parameter of an
examined type. S3 and S4 together are the risk the owner's guidance named: fixing F1 alone and meeting the next
unlisted parameter key in the next editor file. The second batch below is made to show it.

## 2. The checklist

Rhino 9.1.26315.13001. **Do not open-and-save the seven files already there** (corpus v2 holds them by hash; they stay
as they are). New names only: the corpus tool names a hand file by its file name, so a second `h3-consumer-up.ghz`
in `sub\` would collide with the first.

Once, before starting — the image for H8:

    Copy-Item "C:\UDEV\Rook\artifacts\rhino9-gh2\step1a\fixtures\gen\9.1.26315.13001\image-file\pixel.png" "C:\UDEV\Rook\artifacts\rhino9-gh2\fixtures-hand\pixel.png"

**H7 — `fixtures-hand\sub\h7-consumer-sub.ghz`** (the `..\` form, and whether N1 repeats)

1. New document. **Save it first**, empty, as `sub\h7-consumer-sub.ghz`.
2. Place a `Listen`. Slot A: `fixtures-hand\h2-provider.ghz`. Slot B: `fixtures-hand\h1-plain.ghz`. Make B active.
3. Save.

**H8 — `fixtures-hand\h8-stream-image.ghz`** (a `Shout` that streams, the image sampler, edited parameters)

1. New document, saved first under that name.
2. A slider into a `Shout`. Turn streaming **on**, file `fixtures-hand\shout-stream.txt`. Check the file appears.
3. An Image Sampler, image `fixtures-hand\pixel.png`. Move it and change its size once.
4. Data To File, fed by the slider, target `fixtures-hand\out2.ghdata`. Data From File, slot A `out.ghdata`.
5. **Edit one parameter of each:** on Data To File's input and on Data From File's output, change something on the
   parameter itself — rename it, or turn on Flatten or Graft.
6. Save.

**H9 — `fixtures-hand\h9-cluster-siblings.ghz`** (a cluster copied beside itself, cluster parameters)

1. New document, saved first under that name.
2. Slider → Addition → Panel. Select **only the Addition** and make a cluster of it, so the cluster has inputs and an
   output with wires from outside.
3. Copy the cluster and paste it beside the first, at the top level.
4. On the first cluster: change something on one input parameter (rename, Flatten or Graft), and hide the wire of
   one parameter if the editor offers it.
5. Save.

Optional, one more file, if there is a minute: **`sub\h7b-pick-first.ghz`** — as H7, but place the `Listen` and choose
the provider **before** the first save. H7 and H7b together say whether the order of saving and choosing makes N1.

Three lines back, please:

- **D2:** were `h2-consumer.ghz` or `h3-consumer-up.ghz` ever saved in `artifacts\rhino9-gh2\` before `fixtures-hand\`?
  And was the provider chosen before or after the consumer's first save?
- **Left out or different:** …
- **Rhino build**, if it is no longer 9.1.26315.13001.

## 3. What happens when they arrive

1. Corpus v3 = corpus v2 unchanged in place, plus the new files. Each file's expected result is fixed from McNeel's
   tree and table revision 2 before a reader runs.
2. Both readers, unchanged (commit `73b184be`), on the new files; `survey_layout.py` again; the editor-against-interface
   comparison (probe `p13_editor`).
3. Then the revision, in one pass: the probe of where GH2 looks for a carrier (F2); table revision 3 with F1 and
   whatever parameter keys the batch shows; description revision 4; the waiting slips (V2-13, V4-1 to V4-8, the two
   wording faults); bundle v5; both reader sessions; a third acceptance run; then Astra, read-only.
