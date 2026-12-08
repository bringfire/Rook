# Rhino 9 + Grasshopper 2 campaign — hand-over (rewritten 2026-11-22 after four review rounds)

Session: start of the Rhino 9 / Grasshopper 2 campaign for Rook. No commits, no branches, no PRs. Repository
`C:\UDEV\Rook` is clean; everything written is under git-ignored folders (`artifacts\`, `docs\superpowers\`).

An earlier version of this note stated two things as facts that are **not established** — a rule for how
Rhino 9 picks plug-in files, and why the companion failed to load. Both are withdrawn; see the ledger rows
A7–A10.

## Read these, in this order

1. `C:\UDEV\Rook\artifacts\rhino9-gh2\claims-ledger.md` — revision 3. Every claim, its evidence file, what the
   evidence does not cover; section D what was wrong and how it was found; section E the wrong explanation
   each design-critical claim was tested against. **Do not state more than a row says.**
2. `C:\UDEV\Rook\docs\superpowers\specs\2026-11-21-rhino9-gh2-campaign-proposal.md` — revision 3. Assessment,
   opportunities, decisions D1–D3, boundaries B1–B4, slices S0–S11. **Proposal only; nothing approved.**
3. `C:\UDEV\Rook\artifacts\rhino9-gh2\README.md` — GH2 concept map, index of the folder, corrections table.
4. `C:\UDEV\Rook\artifacts\rhino9-gh2\deploy\README.md` — Rook 1.8.0 on Rhino 9: established / not established,
   machine state, scripts, way back.
5. `C:\UDEV\Rook\artifacts\rhino9-gh2\review\` — Astra's reviews (rounds 1–4) and the prompts.

Supporting material: `probes\gh2_probes.py` + `probes\out\run-20261122T123519Z-pid135968\` and
`run-20261122T125629Z-pid212804\` (16 live probes), `api-graph\` (graph revision 2, ~500 MB build, self-test,
mutation check and a publication gate), `research\01…06` (sub-agent reports, each with a review-status
banner — the ledger overrides them), `research\scratch\` (not evidence).

A finding that changes the trust design: **solving a GH2 file runs the scripts of the files it reads from**
(ledger C22a — a provider's C# script ran, and wrote a file, when only the consumer was solved).

## Machine state changed by this session

- Rhino 9 was updated by McNeel's updater (owner's action) to **9.1.26315.13001**.
- **Rook 1.8.0 is staged for Rhino 9**: `%APPDATA%\McNeel\Rhinoceros\packages\9.0\Rook\1.8.0\` (151 files, all
  identical to the Rhino 8 source) + `Rook\manifest.txt` = `1.8.0`. Rhino 9 recorded both plug-ins itself.
  Loads on a plain start (four starts); ping, typed create and a GH1 slider→panel edit verified from inside
  the process.
- The installed **rook2 plug-in** was moved out of Rhino 9's plug-in folder to
  `%APPDATA%\McNeel\Rhinoceros\9.0\_disabled-rooknative-collisions\20261121-234030\Rook2\` (same native
  plug-in id as RookNative; nothing deleted). The `rook2` repository was never touched.
- Rhino 8 (`8.0\Plug-ins\RookNative`): 194 files re-hashed identical; still loads Rook 1.8.0 and answers.
- No Rhino is running. No registry key was written by a script.
- Way back: `deploy\rook-rhino9.ps1 -Action Remove`, then `-Action RestoreRook2` (see the deploy README for
  what that does not restore). That script was found wrong by review in all four rounds and fixed each
  time; it passes 59 tests and its mutation checks, which is necessary, not sufficient. The reviewer's hold on
  relying on it (`review\astra-round4-review.md`) was not lifted, and the fixes made after round 4 are not
  reviewed. Going back by hand is two steps: delete `packages\9.0\Rook\`, move `Rook2` back from the
  quarantine folder.

## Not established (do not repeat as facts)

- First install of Rook on a Rhino 9 profile that has never had it.
- How Rhino 9 chooses which plug-in file to load (two starts behaved differently).
- Why the companion's first three loads by plug-in id failed after staging (one load by path fixed it).
- A real `Faulted` phase in GH2; whether a UI-thread wait on a solve deadlocks (documented risk, not reproduced).

## Practical notes for anyone driving Rhino 9

- `rhino_command _Grasshopper` in Rhino 9 opens GH1 but returns `native_command_bare_no_effect_unverified`;
  follow with `rhino_command_interactive_cancel`.
- Before closing a Rhino that had a GH1 canvas, remove its documents
  (`Grasshopper.Instances.DocumentServer.RemoveDocument`) and set `RhinoDoc.Modified = False`, or a
  "Grasshopper multi-save" dialog blocks the UI thread.
- GH2 loads with no window: `PlugIn.LoadPlugIn(8307876d-a461-4daa-bb77-eb3715925513)` then
  `Grasshopper2.Framework.PluginServer.LoadAllScopedPlugins()`. `rhino_execute` (CPython 3.13, pythonnet) can
  drive the GH2 API for probes; unwrap interface wrappers with `obj.__implementation__` before setting
  anything, and wait for GH2 tasks with a loop around `Rhino.RhinoApp.Wait()`.

## Decided by the owner (relayed 2026-11-22)

- D1: build on Rook `main`; leave the `rook2` repository alone. The installed rook2 plug-in may be moved aside
  only where it conflicts — it did, and was.

- D2 and D3 (decided 2026-11-22, in the campaign session): "we are approved for D2, that seems like a
  requirement, D3 also seems like a requirement as well." D2 = a separate typed GH2 bridge assembly loaded
  only in Rhino 9; D3 = a parallel `gh2_*` tool family.

- Direction (2026-11-22, in the campaign session): GH2 is a shift to a modular codebase and Rook should "fully
  support and leverage that"; the project graph (files, what each publishes and reads) is the candidate spine,
  and is "what the knowledge graph becomes". "Rook should become a contributor" to GraphRoots
  (`github.com/graphroots`; pinned checkout under `D:\RookPipelineQualification\research\2026-10-25-adoption-extension\sources\`).
  Nothing has been sent upstream; anything sent is the owner's to do or approve. The rev 3 slice order is
  canvas-first and has not been revised for this.
- New static evidence, ledger row C22b: a `.ghz` is a zip and a `Listen`'s provider path and name are plain text
  in `Document.root` (`research\archive-dependency-peek\`). Scanned, not parsed.

- **Working draft of the design discussion, written for a second agent to join (2026-11-22):**
  `C:\UDEV\Rook\docs\superpowers\specs\2026-11-22-rhino9-gh2-project-graph-design-draft.md` — the owner's
  decisions in the owner's words (kept apart from what the owner raised but has not decided), the evidence, Claude's undecided proposals (project graph, approaches
  O1–O3) and the open questions. Not a design, not approved.

- **Foundation design, written 2026-11-22, awaiting the owner's approval (no plan before that):**
  `C:\UDEV\Rook\docs\superpowers\specs\2026-11-22-rhino9-gh2-foundation-design.md` — Rook's own bounded reader
  of GH2 files in C# (inside the bridge, doing the check before any open) and in Python (project index, no
  Rhino), built from one written format description and generated fixture files; three identity keys; one
  trusted-roots file; GraphRoots importer as a later step. It replaces the slice order of proposal revision 3
  and keeps its requirements and boundaries.

- The foundation design is now **revision 3** (same path; `.rev1.md` and `.rev2.md` kept beside it). Astra
  reviewed revisions 1 and 2 (`artifacts\rhino9-gh2\review\astra-round5-review.md`, `astra-round6-review.md`)
  and judged neither fit to approve; it judged step 1a plannable. Revision 3 separates inspection (facts) from
  admission (the bridge's decision), fixes admission as requirements A-1 to A-8 with the mechanism left to
  step 4a, and limits the first plan to step 1a (probes and fixtures). Not approved; not reviewed by Astra.
  Do not claim Rook's GH2 check covers "every caller": `rhino_execute` and similar routes go around it.

- **Revision 3 approved by the owner on its stated scope (2026-11-22):** the inspection/admission separation,
  the reader as a target, admission requirements A-1 to A-8, and step 1a. How admission is carried out (step
  4a) returns for approval after steps 1a and 1b have measured GH2's behaviour. The owner asked that Astra
  review the step 1a plan or results and the 4a design, not revision 3.
- **Step 1a plan (written 2026-11-22, awaiting the owner's review and choice of how to run it):**
  `C:\UDEV\Rook\docs\superpowers\plans\2026-11-22-rhino9-gh2-step1a-probes-and-fixtures.md`. Probes and
  fixtures only, everything under `artifacts\rhino9-gh2\step1a\`, no commits. Astra read the first draft
  (`artifacts\rhino9-gh2\review\astra-round7-review.md`: fit after changes; claims checked in
  `astra-round7-check.out.txt`) and the plan was rewritten around its findings. The plan needs the owner for:
  six hand-saved files, an elevated terminal for a file trace, a choice on network during two runs.
- Ledger row C22b corrected (the second stored form is the relative path). No GH2 files exist on this machine
  outside the campaign folder and the Rhino 9 install.

- **Step 1a is running (owner: "Yes, start", 2026-11-22).** Resume from
  `C:\UDEV\Rook\artifacts\rhino9-gh2\step1a\progress.md` and `step1a\README.md`. Done by 2026-11-23: tools and
  harness, P-0, minimal fixtures, the oracle, and Task 4 (holding and the constructor route) without the file
  trace — results in `step1a\report\stop-conditions.md`. Waiting on the owner: one elevated line for the file
  trace, and their word before Tasks 5–12. A Rhino 9 (pid 185800 when this was written) is left running for the
  probes; it holds no user document.

- **Step 1a run to its report (2026-11-23).** Read `C:\UDEV\Rook\artifacts\rhino9-gh2\step1a\report\step1a-report.md`
  first; `cases.md` indexes all 124 records (39 replayed in a second process, none unstable); ledger section F
  holds the measured claims. Never run: the kernel file trace (needs the owner's elevated line), so nothing says
  which file Rhino opened. Not measured: editor-saved files (the owner's six files had not arrived). Astra's read
  of the results: `artifacts\rhino9-gh2\review\astra-round8-review.md`. A Rhino 9 (pid 218996 when written) is
  left running for the probes; it holds no user document. Step 3 has not been planned.
  Astra's round 8 verdict: fit to plan step 3 from after corrections (made the same day); step 1a qualified no
  admission mechanism for step 4a. The corrected report has not been re-read by Astra.

## Open with the owner

- How strict the open-time trust rule should be (proposal B1), put to him after he asked about ledger C22a.
- The licence position on reading McNeel's assemblies at IL level and keeping text derived from their files
  (inventory at the end of `api-graph\README.md`).
- The step 1a plan: his review, and how to run it. His six hand-saved GH2 files (design appendix, H1–H6).
- How far admission requirement A-3 (refuse any McNeel type not in the examined-types table) is workable:
  step 1a measures the share of shipped definitions it would refuse and how few type families would change
  that. It does not treat any type as examined by inheritance.

## Step 3 status (written 2026-11-23, late) — resume from `C:\UDEV\Rook\artifacts\rhino9-gh2\step3\progress.md`

- Plan: `C:\UDEV\Rook\docs\superpowers\plans\2026-11-23-rhino9-gh2-step3-format-and-readers.md`. Tasks 1 to 9 are done; nothing is committed.
- Worktree `C:\UDEV\Rook\.claude\worktrees\gh2-reader` (branch `feat/gh2-reader` from `main`), untracked `gh2\`: `contracts\` (table, limits, refusal codes, canonical form + 27 vectors, schema, command line), `acceptance\bounded_run.ps1`.
- Local: `step3\description\format-description.md` (revision 1), `step3\bundle\v1\` FROZEN (revision a1acf9adcf1d7a459fc53dd117a4660e99d689029ac996ca7a4020bcf62d106a), `step3\corpus\corpus.v1.json` (3,921 files GH2 wrote + 193 made cases, every one with its expected disposition), `step3\expected\`, `step3\negatives\`, `step3\boundary\`, `step3\limits\`, `step3\report\table-account.md`.
- WAITING ON THE OWNER: two proposed session cards — `task_3847c3de` (R1, C# reader) and `task_ce9666b3` (R2, Python reader). The app refuses to start a session from a relayed turn; the owner starts them with a click. Each writes one folder under `gh2\` from the bundle only and ends with a report (paths opened, assumptions, test results).
- Then: Task 13 acceptance (compare both readers with each other, with `step3\expected\`, with `oracle.exe dump --canonical`; run everything under `bounded_run.ps1`; open the reserve for the first time; classify every failure before changing anything; the executor edits no reader). `accept.py` is not written yet.
- Known before acceptance: 4 reserve files are expected to fall outside the table's rows (seen only as a tally). Three reserve fixtures were opened once by an early probe (recorded as a slip).
- Calls waiting for the owner: CP-8 (persistent data and metadata left out of table revision 1); permission to commit on `feat/gh2-reader` in the owner's own words; the licence question (now also covers readers, contract, table, vectors).
- Done since: Task 10 (provider prediction) and Task 14 (containment), both languages, under `gh2\support-py\` and `gh2\support-cs\` (55 Python and 56 C# tests pass). Not started: `step3\tools\accept.py` for Task 13, Task 15 (the owner's hand-saved files — `fixtures-hand\` is still empty), Task 16 (report, ledger rows, Astra round 10).
- Rhino 9 pid 34788 was used for the step 3 probes and is still running.

## Step 3, acceptance of bundle v1 (2026-11-23) — details in `artifacts\rhino9-gh2\step3\progress.md`

- Both readers are written (sessions `local_96f05bd7-…` R1 C#, `local_83d42fb0-…` R2 Python). Records: `step3\report\acceptance-v1-dev-heldout-cases.json`, `acceptance-reserve.json`, `named-defects.json`, `reader-assumptions.md`.
- Result: the two readers agree with each other on every file; with the expected outputs and McNeel's tree on every file that is read, reserve included; 1 cause-parameter difference where the description was silent; 4 reserve files GH2 wrote are refused because table revision 1 lacked fields.
- NOT accepted yet. Next: bundle v2 (description revision 2, table revision 2, corrected codes file, new cases), tell both sessions what changed (SendMessage to their ids), re-run `accept.py`.
- Waiting on the owner: an output-size limit in the contract; whether the editor's four stamp keys are allowed on every examined type by rule; then, after acceptance passes, permission to commit in the owner's own words.

## Step 3, bundle v2 (2026-11-23)

- The owner decided: editor stamp keys on all six types by rule E-1; a `result_bytes` output limit (16 MiB); commit on `feat/gh2-reader` when acceptance of v2 passes (no push, PR or merge).
- `step3\bundle\v2\` is frozen (revision ed866007bfa650d1ec8a09c1cf0d61839e7fa4592dae8a130a1daf202eeeb2a2); `CHANGES.md` inside lists every change. Both reader sessions were told and are updating their readers.
- When both report: `python -I step3\tools\accept.py run --reader r1=step3\out\accept-specs\r1.json --reader r2=step3\out\accept-specs\r2.json` (all sets and cases), `accept.py evaluate`, `mutate_reader.py`; if it passes, commit everything under `gh2\` on `feat/gh2-reader` (no Co-Authored-By line), re-run the evaluation with `--commit <sha>`; then Task 16 (report, ledger rows, Astra round 10).

2026-11-23, later: bundle v2 had one wrong case (`limit-array_elements-at`, found by both reader sessions) and a shifted held-out split; both fixed, **bundle v3 frozen** (revision 445ceb4d…, `step3\bundle\v3\`, change list `step3\description\CHANGES-v3.md`). No format rule changed. Both reader sessions are bringing their readers to v3. When both report: `accept.py run` on all sets and cases, `evaluate`, `mutate_reader.py` (now reads v3), then — only if acceptance passes — commit `gh2\` on `feat/gh2-reader` (no Co-Authored-By, no push), `evaluate --commit <sha>`, report, ledger rows, Astra round 10. Ledger: `step3\progress.md` (end).

## Step 3 accepted and committed (2026-11-23)

- **Commit `b6b67102` on `feat/gh2-reader`** (worktree `C:\UDEV\Rook\.claude\worktrees\gh2-reader`): 76 files, all under `gh2\`. Not pushed, no PR, not merged. Every merge needs the owner's explicit approval; the licence question gates merge and publication.
- Acceptance of bundle v3 (revision `445ceb4d…776b95`), run on that commit: 8,074 runs per reader, 32,984 comparisons, 0 failures over all 3,921 files and 212 made cases; 14 of 14 planted defects caught; both sessions' test counts re-run and equal to their reports.
- Read first: `artifacts\rhino9-gh2\step3\report\step3-report.md` (section 12 = what is not shown; section 14 = the owner's decisions). Ledger: `step3\progress.md`. Claims ledger: section G.
- Astra round 10 (read-only) was started on the results: `artifacts\rhino9-gh2\review\astra-round10-prompt.md` → `astra-round10-review.md` / `-log.txt`. Each finding is to be verified before anything changes.
- Open: Task 15 (the owner's `H1`–`H6` in `artifacts\rhino9-gh2\fixtures-hand\`); `PersistentData` probe + table revision before 4a; the file trace before 4a/1b; three table-file validity rows where the readers may differ (`step3\report\reader-assumptions.md` V3-1..3); `D:\rook-step3-scratch\` for the owner to delete; Rhino 9 pid 34788 may still be running.

## After Astra round 10 (2026-11-23, latest)

- Astra found 11 faults in the accepted step 3 results; all 11 held. Fixed via description revision 3 and **bundle v4** (revision 2df9892c…c7ae57); both reader sessions reworked their readers. Acceptance on v4: 8,093 runs per reader, 33,125 comparisons, 0 failures; 14 of 14 planted defects caught.
- **The v4 work is in the worktree, not committed** (30 changed + 4 new files under gh2). Commit b6b67102 (accepted on v3) is unchanged and still holds a containment bug and the v3 readers. The owner was asked whether to make a second local commit (report section 14, D0); hold until answered.
- Read first: step3 report (rewritten), ledger end, reader-assumptions (V4 rows), claims-ledger section G corrected rows.

- **2026-11-23, later: the v4 fixes are COMMITTED as 73b184be on feat/gh2-reader** (the owner said "Yes, commit locally"); two commits on the branch now (b6b67102, 73b184be), working tree clean, nothing pushed, no PR, not merged. Use 73b184be: b6b67102 has the containment bug and the v3 readers.

## Task 15 done (2026-11-23, later)

**TASK 15 DONE, 2026-11-23 (latest state; read `artifacts\rhino9-gh2\step3\report\editor-saved.md`):** Aaron's hand-saved files arrived (7 archives; H2 is two) in `artifacts\rhino9-gh2\fixtures-hand\`. Corpus v2 = v1 + these (`step3\corpus\corpus.v2.json`, `tools\corpus_v2.py`); dispositions were fixed before any reader ran. Both readers (commit `73b184be`, unchanged) gave exactly the fixed results: 5 read, 2 refused. Second acceptance run on corpus v2: 8,105 runs per reader, 33,183 comparisons, 0 failures (`report\acceptance-corpus-v2.json`). The two refusals are gaps in the CONTRACT, not reader faults: F1 `h5-files` — the editor stores a layout bag (`CustomValues`/`Attr.Bounds`) on a Data From File output parameter that table revision 2 does not list; F2 `h4-clusters` — a nested cluster refers by hash to a document carried in the ENCLOSING `Objects` list, a form the description lists as unsupported; GH2 reads it. A what-if showed one obstacle per file. Editor against interface (step 1a's P-13, probe `step1a\probes\p13_editor.py`): with all content flags the interface writes everything the editor wrote; the editor adds `canvas.png`, undo history and sometimes projection items beyond the generator's default flags. **NOT started, waiting for Aaron:** table revision 3 + description revision 4 (needs a probe of GH2's lookup scope first) + bundle v5 + both reader sessions + a third acceptance run. Two questions put to him: were `h2-consumer` / `h3-consumer-up` ever saved one folder up (their stored relative form is `.\fixtures-hand\…`); and whether to save the three things that came out different (H3 not in `sub\`, H5's Shout does not stream, H4 has no cluster copied beside itself). Lesson kept: the hand-over note's "skipped/different" line came back as unfilled template text — read the files to see what differs, never assume the checklist was followed. Rhino 9 was started and closed by me for the probe (no process left).

**AFTER TASK 15, 2026-11-24 (latest state; read `artifacts\rhino9-gh2\step3\report\hand-batch-2.md`):** Aaron said "Not yet" to the next revision and forwarded an adviser's guidance to follow: a SECOND SMALL BATCH of hand files first, then ONE revision (table 3, description 4, bundle v5) in one pass, Astra after v5's acceptance. Checklist given to him: H7 `fixtures-hand\sub\h7-consumer-sub.ghz` (saved first, then a Listen with `..\` targets), H8 `h8-stream-image.ghz` (a Shout that streams, an Image Sampler on `pixel.png`, Data To File / Data From File with one edited parameter each), H9 `h9-cluster-siblings.ghz` (a cluster with inputs and an output, copied beside itself, one edited parameter), optional `sub\h7b-pick-first.ghz`; and the D2 answer (were H2/H3 ever saved one folder up; was the provider chosen before the first save). New names because `corpus_v2.py` names a hand file by its file name. Checked beforehand with `step3\tools\survey_layout.py`: F1 is the only unlisted keyed-bag key on an examined type in corpus v2, BUT McNeel's shipped files carry `ModifiedBy`/`ModifiedAt`, `Attr.Pivot`, `__hiddenWires`, `DefaultOutput` on parameter bags of other types, which the table lists on no examined type's parameter — the batch is made to show whether the 9.1 editor writes them there. **WAITING for Aaron's files and D2 answer; nothing else started.** On arrival: corpus v3 = v2 in place + the new files, expected results fixed before any reader runs, readers unchanged, then v5 (lookup-scope probe first; V2-13 and V4-1 to V4-8 go in).

N1, the owner's answer, 2026-11-24: `h2-consumer.ghz` and `h3-consumer-up.ghz` were NEVER saved one folder up ("Never"). So the stored relative form `.\fixtures-hand\h2-provider.ghz`, which leads nowhere from the file's own folder, is what the 9.1 editor wrote for a top-level Listen (class: BYTES + the owner's statement). It matches what GH2's factory gives when handed the consumer's FOLDER in place of the consumer file (`p13_editor.pathless-relative`). Still not known: whether the provider was chosen before or after the consumer's first save (H7 and the optional H7b are made to show it), and which form GH2 uses to open the provider. For step 4a: a higher-preference relative form that does not exist is the normal state of an editor-saved top-level Listen, so A-5 as written would refuse such files for solve-capable operations; 4a's design has to take this up. Not a step 3 contract matter: the readers report both stored forms as they are.

**BATCH 2 + BUNDLE v5, 2026-11-24 (latest state; read `artifacts\rhino9-gh2\step3\report\editor-saved-2.md`, ledger `step3\progress.md` from "2026-11-24 (later)"):** Aaron's second batch (h7, h7b, h8, h9) arrived with his go-ahead for the v5 revision. Corpus v3 (v2 + 4): both UNCHANGED readers gave the pre-fixed results (2 read, 2 refused; full run 8,111 runs per reader, 0 failures). Probe P-15 (`step1a\probes\p15_lookup.py`): GH2 writes a hash-only cluster only when a carrier is EARLIER in the same or an ENCLOSING list; otherwise it stores the document again. v5 = table revision 3 (14 additions on parameter bags; rule E-2 is MINE — it allows `ModifiedBy`/`ModifiedAt` on parameter bags by rule without a 9.1 witness; Aaron may strike that), description revision 4 (§7 "carriers in scope", C-5 counts the depth a document is USED at, `{field}` capped at 512 bytes), refusal-codes revision 3, canonical-form revision 4; corpus v4 (`expected-v5\`); **bundle v5 frozen, revision `e7a3c118…15c6`**; four contract files changed and UNCOMMITTED in the worktree (`feat/gh2-reader` still at `73b184be`). Both reader sessions were told (R1 `local_96f05bd7-…`, R2 `local_83d42fb0-…`). **NEXT when both report:** re-run their test claims, `accept.py run --tag v5 --corpus-version 4 --sets dev,heldout,reserve,hand,cases` + `evaluate`, T-5 (`mutate_reader.py`, point it at `bundle\v5`), then Astra read-only (round 11), then fill section 7 of `editor-saved-2.md`, `step3-report.md`, `reader-assumptions.md`. No commit of v5 until Aaron says so. Still unwitnessed from the editor after two tries: a streaming Shout, a `..\` relative form. N1: the editor writes a relative Listen form that leads nowhere when the provider is chosen after the document has a path (3 of 4 fit) — matters for A-5 in step 4a. Rhino 9 started and closed by me (no process left).

**BUNDLE v5 ACCEPTED, 2026-11-24 (latest state):** both reader sessions implemented v5 test first; their counts reproduce (R1 2,559 / 334; R2 4,831 / 456; `step3\out\v5-own-tests.log`). Third acceptance run, corpus v4: 8,160 runs per reader, 33,439 comparisons, 0 failures (`step3\report\acceptance-v5.json`); all 11 hand files and all 14 lookup files are read by both and agree with GH2's report. **NOT committed**: `feat/gh2-reader` is still `73b184be`; the v5 contract and reader changes sit uncommitted in the worktree and wait for Aaron's word (as the first two commits did). Faults of mine on the way: bundle v5's change list omits 5 cases it carries; a wrong sentence at the end of description §7 ("shorter"); `expected.py` named the key instead of the child for a node-valued key since v1 (fixed, no expected output changed). Open with Aaron: commit of v5; rule E-2's stamp keys (mine, no 9.1 witness); N1 for step 4a. Astra round 11 (`review\astra-round11-prompt.md` -> `-review.md`) and the named-defects run at v5 (`step3\out\named-defects-v5.log`): see the ledger's last lines for their outcome.

**ASTRA ROUND 11 DONE, 2026-11-24 (latest state; ledger `step3\progress.md`, "ASTRA ROUND 11"):** verdict — the v5 acceptance holds, no undercount, no reader disagreement on the cluster rule. Ten findings, each verified by me: three faults in MY checking tools fixed (`check_lookup.py` now checks against the file itself; `expected.py` C-6 at a carrier; `check_expected.py` no longer skips a hand file) with no expected output changed and acceptance re-evaluated at 0 failures; the "exactly when" claim was then measured (three more arrangements, ten in all, second saves reopened; GH2 refuses a cyclic cluster assignment); all 14 named defects caught at v5. **No bundle v6**: what needs a reader or a rewording waits for the next revision (`step3\report\reader-assumptions.md` V5-1 to V5-12: §7's last sentence, the table path grammar where R1 and R2 differ, R1 building a long name before cutting it, the unresolved cause's wording, a zero-limit case, the change list's errors) — to go with the `PersistentData` table revision before step 4a. **Waiting for Aaron:** (1) a third local commit on `feat/gh2-reader` for the v5 work (uncommitted in the worktree, HEAD still `73b184be`); (2) rule E-2's two stamp keys (mine, no 9.1 witness); (3) N1 and Astra's R11-05 for step 4a (an editor-saved Listen's relative form can lead nowhere; H5 reads and writes the same file; streaming off with a stream path). Rhino 9: none left running.

**V5 COMMITTED, 2026-11-24 (latest state):** Aaron answered: keep rule E-2's stamp keys; commit locally; fold Astra's leftovers into the pre-4a `PersistentData` revision (no bundle v6). Commit `e289652f` "feat(gh2): read files saved in the GH2 editor (bundle v5)" on `feat/gh2-reader` — 21 files under `gh2\`, no Co-Authored-By, NOT pushed, no PR, not merged; tree clean; `acceptance-v5.json` stamped with it. Step 3 now stands at three local commits (`b6b67102`, `73b184be`, `e289652f`): use `e289652f`. The list for the next revision is in the ledger ("FOR THE NEXT REVISION") and `step3\report\reader-assumptions.md` V5-1 to V5-12. Open: the licence question before any merge or publication; the `PersistentData` probe + table revision with that list; the file trace, N1 and Astra R11-05 before step 4a / 1b.

**STEP 2 PLANNED, 2026-11-24 (latest state):** Aaron closed step 3 at `e289652f` and ruled: the licence question does not block while everything under `gh2\` stays local/private (he knows Scott Davidson and Callum Sykes at McNeel; "we'll build this cleanly and share it with McNeel once it's ready to shine"); `feat/gh2-reader` stays local (no push/PR/merge); `PersistentData`, the file trace and the v5 leftovers stay parked for step 1b / before 4a. He asked for step 2: "Rook installs and runs cleanly on Rhino 9 (side-by-side with Rhino 8 / Rook 1.8.0 completely untouched, and rook2 untouched)" — check the machine, write the plan before any code change. Done: inventory in `artifacts\rhino9-gh2\step2\inventory\`; plan `docs\superpowers\plans\2026-11-24-rhino9-gh2-step2-rook-on-rhino9.md` (draft 2 after Astra round 12, `review\astra-round12-review.md`); ledger `step2\progress.md`. NOT approved; nothing in the repository changed. Machine facts worth keeping: NO Rhino 9 C++ SDK here (only Rhino 8 SDK 8.29; VS 2022 with v143 only; McNeel says Rhino 9 loads Rhino 8-SDK plug-ins and its own SDK wants the v145 toolset); `HKLM\…\Rhinoceros\7.0\Install` holds Rhino 9's paths (never detect by "a McNeel key exists"); Rhino 9's two Rook records point into the staged package, who wrote them is not established; Windows' uninstall entry for Rook reads 1.7.0 / 2026-10-19 although the 1.8.0 setup ran on 2026-11-21 (its log is in `%TEMP%`) — unexplained, tell Aaron; the released `RookNative.rhp` and `net8.0\Rook.rhp` are byte-identical in Rhino 8's folder and the Rhino 9 package and match the release manifest; Hyper-V is running and a local account `rook-testing-user` exists (purpose unknown). Astra's root finding, to keep in mind for all install work: decide FIRST who may change the existing installation — my draft 1 let a new installer upgrade Rook 1.8.0 on Rhino 8 and its "Rhino 8 unchanged" test (file lists + final hashes) could not see the main installer's unconditional deletes, uninstall list, process sweep or client registrations. Draft 2: requirement I-2 = a closed list of writes shown five ways; measurement (Task 4) runs every case from a restored baseline, one variable per case, first and second start, no repair. Waiting for Aaron: D1 (recommended: a separate small "Rook for Rhino 9" setup with its own identity carrying the released 1.8.0 files, main installer untouched until the next release), D2 (test account with scripted baseline restore + one VM), D3 (released binaries, no Rhino 9 SDK build). Also corrected: with several hosts and no binding, Rook's tools refuse changing calls and auto-select reads with a warning (`targeting.py`) — but `rhino_sessions` shows no Rhino version.

**STEP 2, PHASE A RUNNING, 2026-11-24 (latest state; ledger `artifacts\rhino9-gh2\step2\progress.md`):** Aaron answered — D1: O1 ("only add Rhino 9 beside 1.8.0; leave 1.8.0 untouched"; so NO product code change in step 2, a separate small Rhino 9 setup comes in Phase C after the measurement); D2: `rook-testing-user` is his old disposable test account (April), usable; he runs Task 4 there when away from the desk; 1 run per diagnostic case, 2 on the winning mechanism; D3: O1 (released 1.8.0 binaries). The Hyper-V answer came back as UNFILLED TEMPLATE TEXT — ask again; rows R-14/R-15 wait. Built and tested (31 tests, 14/14 broken rules caught): `step2\tools\` — `snap.py` (narrow/wide snapshots, compare), `baseline.py` (record/restore Rhino 9's per-user state; refuses outside the test account), `cases.json` (14 fixed cases), `observe.py` (watches a Rhino process from outside: modules, windows, RookNative's discovery record and companion-load log — never calls Rook), `run_cases.py preflight|attended|unattended|finish`; run sheet for Aaron `step2\RUN-SHEET.md`. Payload = the 93 files the 1.8.0 setup wrote (from its log in `%TEMP%`). WAITING: Aaron runs the run sheet; then I read `step2\evidence\task4\rook-testing-user\`, write `report\registration.md` and `report\mechanism.md`, Astra round 13, and put the mechanism to him (Task 6) before any Phase C work. Done meanwhile: `report\feature-sweep.md` — Rook 1.8.0 in Rhino 9 passes ping/create/GH1 edit/chat service/viewport/export/chirp; `Compat.exe` clean (it checks ONLY assemblies named on its command line — a run naming none passes vacuously). Findings to keep: this profile's Rhino 8 Rook folder has 101 files the installer did not write (dev leftovers) and the staged Rhino 9 package was copied from that mixture; `rhino_viewport` reports the requested size while writing the view's size (both hosts); a Chirp pin named `text` does not compile; an unknown Rhino command-line switch is taken as a file name and raises a modal "File Open Error" (don't pass `/safemode`). Tooling facts: machine-wide Python at `C:\Program Files\Python312` (usable from any account, `-I`); `C:\UDEV\Rook` is writable by any signed-in account; Rhino licence files live under `%APPDATA%\McNeel\Rhinoceros\6.0\License Manager`; RookNative writes `%LOCALAPPDATA%\Rook\discovery\{instance-<pid>-native.json, companion-<pid>.json, companion-load-<pid>.log}`; the Inno setup log prints a summer file's time one hour off (daylight saving).

**VM ROWS DEFERRED, 2026-11-24:** asked again about Hyper-V, Aaron answered "Defer VM rows". Rows R-14 (clean machine: Rhino 8 + Rook 1.8.0 by its real installer, then Rhino 9) and R-15 (Rhino 9 without Rhino 8) are NOT run in step 2; my reading (not his words) is that they move to the plan for the next Rook release. Consequence to keep saying: step 2 shows the Rhino 9 setup on this one machine only — never call it tested on a clean machine until those rows are run. Still waiting: Aaron runs `step2\RUN-SHEET.md` in `rook-testing-user`.

**BACKGROUND RUN PREPARED, 2026-11-29:** Aaron asked how to run Task 4 without disrupting the machine; chosen direction = the local background run in `rook-testing-user` (he asked what to install or prep: nothing). `run_cases.py unattended background` now exists: a control start of Rhino 9 without Rook at the screen, he switches user, a second control once Windows reports the sign-in disconnected; cases run only if both are normal; every start records who had the screen and other accounts' Rhinos. A Rhino in his own account no longer refuses the run. 43 tests, 23/23 broken rules caught. Never observed yet: Windows reporting `disconnected`, Rhino 9 starting away from the screen, the licence allowing Rhino in both accounts at once. Cloud findings worth keeping: Rhino on Windows Server needs core-hour billing (separate Cloud Zoo team); a single-user licence runs on one computer at a time; Shadow PC is the only easy cloud option and has no snapshots. Machine facts: 63 GB RAM, 24 logical processors, RTX 5090, Windows Sandbox not enabled, I cannot list Hyper-V guests (permission refused; not worked around); the test account is enabled, in Administrators, last signed in 2026-04-08. STILL WAITING: Aaron runs `step2\RUN-SHEET.md` (preflight, attended, then 2a or 2b).

**`feat/gh2-reader` PUSHED, 2026-12-07:** Aaron asked whether the Rhino 9 / GH2 work was on the remote for use on another machine; to my three options he answered "wtf? Why would we chose anything but O3?" (O3 = push the branch to the private repo). Pushed `feat/gh2-reader` = `e289652f` to `origin` (`bringfire/Rook`, private), upstream set; 3 commits, 81 files, all under `gh2\`, 1.27 MB; NO PR, NOT merged — those still need his word. This replaces "keep feat/gh2-reader local" from 2026-11-24. STILL ONLY ON THIS MACHINE: the eight campaign plans/designs under `docs\superpowers\` (git-ignored, 367 KB), `artifacts\rhino9-gh2\` (git-ignored; 152,666 files, 2.96 GB — step3 1.39 GB / 142,336 files, api-graph 853 MB, step1a 415 MB, step2 160 MB), my memory files and the hand-over note. Proposed to him, not done: a second never-merged branch carrying the small working set (plans, designs, ledgers, reports, Step 2 tools); the bulk evidence stays here.

**WORKING PAPERS PUSHED, 2026-12-07:** on Aaron's "Yes, push them", branch `campaign/rhino9-gh2-workspace` = `e9553bd0` (main `caa6c8aa` + one commit, 64 files, 4.7 MB) is on the private `origin`: the eight campaign plans/designs, `claims-ledger.md`, `README.md`, each step's `progress.md` and `report\` folder, `step2\RUN-SHEET.md`, `step2\tools\`, and `artifacts\rhino9-gh2\WORKSPACE-BRANCH.md` (what it is, what is left out, how to place the files). NEVER MERGE IT, no PR. Left on the desktop by rule: JSON result files over 1 MB (14 files, 91.5 MB — the `acceptance*.json` dumps, the 1a census and table v0) and everything else under `artifacts\rhino9-gh2\` (~2.9 GB), plus my memory notes. On another machine, from the main checkout: `git fetch origin`, then `git restore --source origin/campaign/rhino9-gh2-workspace --worktree -- artifacts/rhino9-gh2 'docs/superpowers/*/*rhino9-gh2*'` (tried in a throwaway checkout: 64 of 64 placed and identical, `git status` empty). How the branch is written, to update it later WITHOUT switching branches: `GIT_INDEX_FILE=<temp>`, `git read-tree <branch tip>`, `git add -f --pathspec-from-file=<list>`, `git write-tree`, `git commit-tree -p <branch tip>`, move the branch, push. Scanned before pushing: no e-mail address, key or credential in the 64 files.

**NOTES ADDED TO THE WORKSPACE BRANCH, 2026-12-07:** on Aaron's "Yes, add notes", a second commit on `campaign/rhino9-gh2-workspace` adds `artifacts\rhino9-gh2\notes\`: copies of 13 memory files (this one; the seven it links to; `llm-tooling-standard`, `verify-branch-base-before-creating`, `merge-gate-requires-explicit-approval`, `private-repo-counts-as-private`, `companion-release-build-deploys`) under `notes\memory\`, and the hand-over note as `notes\hand-over-note.md`; it also refreshes `step2\progress.md` and `WORKSPACE-BRANCH.md`. The copies are written into the commit as blobs (`git hash-object -w --path=…`, `git update-index --add --cacheinfo`) — there is NO `notes\` folder on the desktop. They are a snapshot: the originals under the user profile stay the source and go on changing; a session on another machine that finds both should trust the newer. Scanned before pushing: no e-mail address, key or credential; people named are Aaron and the two McNeel contacts. The branch tip is whatever `git rev-parse origin/campaign/rhino9-gh2-workspace` says.
