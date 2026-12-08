# Step 1a — stop conditions, first version (after Task 4, 2026-11-23)

> **Superseded as the current statement by section 3 of `step1a-report.md`**, which adds SC-3, SC-4 and SC-5
> and the results of Tasks 5–11. Kept as written at the Task 4 checkpoint. One thing below was resolved since:
> the junction and empty-place cases were re-run with a fresh unheld control for each held case (same result).

Scope of everything below: Rhino 9.1.26315.13001, Grasshopper2 plug-in set `27927a39…` (15 plug-ins, all shipped
in the Rhino 9 install and signed by McNeel, 1,561 types), GH2's ordinary open through its interface with all
`DocumentIO` flags off (`trackFiles`, `reportErrors`, `retainRoot`, `resolvePlugins` = false) unless stated,
small fixtures this campaign wrote, one process (pid 185800), ordinary solves started by the probe that ran to
completion. Records: `out\run-20261123T010455Z-pid185800\`. **The file trace was not running**, so nothing
here says which file the Rhino process opened or when; what is established rests on the holders' and
changers' own logs (separate processes), on which value the consumer received, and on which provider's
script left a line.

## SC-1 — can GH2 open a file whose bytes and path are held?

**Not met for a single file (GH2 opens it). Still provisional** — see what is missing.

| Question | Answer | Record |
|---|---|---|
| Which holds by another process does GH2's open tolerate? | It opened under `DenyDelete` and under `DenyWriteDelete`. It failed (sharing violation) under `DenyRead` and `DenyAll`. Control with no hold: opened. | `p06_holding.open-share-modes` |
| With the file held `DenyWriteDelete`, can another process rewrite, delete or rename it before GH2 opens it? | No: each attempt failed (logged by the process that tried), and GH2 then opened the file unchanged. Unheld twins: each change succeeded and GH2 saw it. | `p06_holding.open-held-rewrite`, `-delete`, `-rename` |
| Is there another way in, from bytes already in memory? | Yes. `Document(IReader)` over the bytes of the file's `Document.root` entry gave the same objects, wires and settings as the ordinary open for three fixtures; undo and redo work; a consumer built this way reached its provider when solved; it needs no file (built with the source moved away, where the ordinary open failed). | `p07_reader_ctor.*` |
| How does a constructor-built document differ? | It has **no path** (`HasPath` false) whatever path hint is given; it is in GH2's document list; its hash equals the opened document's; identities are new on every open by either route. It is handed only `Document.root`: **the file's manifest never reaches it.** | `p07_reader_ctor.ctor-registration`, `ctor-plugins-met` |

Missing before SC-1 is settled: the constructor route against the manifest cases of Task 11 (an unmet
requirement, a conflicting manifest); what a document with no path does with a **relative-only** provider
path (P-3; only the two-form path could be made so far); the open with the other `DocumentIO` flags on.

## SC-2 — can inputs be held through a solve?

**Not met for files, folders and a junction's own link: they can be held. Met for an empty place: it cannot
be kept empty by a handle.** The consumer in every case read two providers; the first one's script waited at
a barrier while another process attempted one change, so held and unheld runs had the same order of events.

| What another process tried during the solve | Unheld | Held | Record |
|---|---|---|---|
| Rewrite the provider file with other content | Succeeded. The consumer received the **swapped** value and the swapped file's script ran. | Failed (`DenyWriteDelete` on consumer and both providers). The consumer received the original value. The solve completed with all three files held. | `solve-held-rewrite` |
| Delete the provider file | Succeeded. The consumer received nothing, with the message "No shouting object which matches the 'Spacing' pattern could be found." The solve still reported Completed. | Failed. Original value. | `solve-held-delete` |
| Rename the provider file | As delete. | Failed. Original value. | `solve-held-rename` |
| Rename the provider's folder | Succeeded; as delete. | Failed (a handle on the folder). Original value. | `folder-rename` |
| Re-point a junction on the provider's path to another folder | Succeeded. The consumer read the provider in the **new** target. | Handle on the **junction itself**: failed; original value. Handle on the **folder the junction pointed at**: the re-point **succeeded** and the consumer read the new target. | `junction-swap-unheld`, `-held-junction`, `-held-target` |
| Create a file at an empty place the consumer's relative path points at (its absolute path pointing at an existing provider) | Succeeded. The consumer received the **new file's** value and its script ran. | The same, with the parent folder held with or without write sharing: the file was created and used. | `empty-place-held-parent`, `-denywrite` |

What this says for the design's requirements, and no more:
- A-6 ("the inputs hold still") is achievable for the bytes of admitted files and for a folder or junction on
  the path **if the link itself is held, not its target**.
- A-5's rule stands as written: an empty place GH2 could come to prefer cannot be held empty by a handle, so
  a solve with such a place has to be refused (changing folder permissions was not tried — GC-14).
- The path to a provider is resolved when the provider is read, during the solve, not when the consumer is
  opened: a change made after the open and before the read took effect in every unheld case.
- The stored path through a junction keeps the junction's own name (`…/j/prov.ghz`, relative `./j/prov.ghz`).

Limits of these cases: one layout (the gate provider was read first each time; the order is observed, not
guaranteed); the unheld junction and empty-place sets served as control for more than one held case, and on
their second and third use the change had already been made (their first run is the control that counts);
`write-target` (a held output of a `Shout` with streaming) and `junction-swap-before-open` were not run —
the first moves to Task 7 where `Shout` streaming is built, the second is covered by the at-the-barrier case.

## SC-3, SC-4, SC-5

Not yet measured (Tasks 7, 10, 11).

## Still to do in Task 4

The file trace (Task 2): the elevated line has not been started. With it, the same cases are re-run to add
which file the Rhino process opened and when.
