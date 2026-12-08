# Rhino 9 and Grasshopper 2 campaign — assessment and proposal

- **Status:** proposal, revision 3 (2026-11-22). Revised after four reviews found claims that went beyond
  their evidence (section 10). Nothing here is built. **D1 is decided** by the owner: build on Rook `main`,
  leave the `rook2` repository alone. **D2 and D3 are decided** by the owner (2026-11-22): option A for
  both — "we are approved for D2, that seems like a requirement, D3 also seems like a requirement as
  well." The design document is the next step; the licence question (B3) is still open.
- **Evidence:** `artifacts\rhino9-gh2\` (git-ignored). Every finding below cites a row of
  `artifacts\rhino9-gh2\claims-ledger.md`, which names the saved evidence and what it does not cover.
  Tags: **[LIVE]** observed in Rhino 9 with probe and output saved · **[DOC]** McNeel's documentation ·
  **[STATIC]** inferred from the assemblies — what the code can do, not what it did · **[?]** not established.
- **Tested against:** Rhino 9.1.26315.13001, .NET 10.0.15, Rook 1.8.0 (`cb45ec17`). One machine.

## 1. What the owner asked for

1. Rook deployed to Rhino 9 so compatibility work can begin.
2. A full understanding of Grasshopper 2's structure, with a graph of its API if that helps.
3. Beyond solid competence at building with GH2: what GH2 newly makes possible for a more robust,
   professional Rook — in particular for large collections of definitions.

## 2. Where things stand

### 2.1 Rook on Rhino 9

Established on this machine [LIVE A1–A6]:

- E1. RookNative 1.8.0 and its companion load in Rhino 9.1 from Rhino 9's package folder on a plain start.
- E2. That Rhino 9 answers ping, creates geometry through a typed route, and Rook's Grasshopper 1 tools
  created and wired a slider and a panel on GH1 inside Rhino 9 (checked by an in-process read).
- E3. Rhino 8 still loads Rook 1.8.0 from its own folder; its 194 Rook files are unchanged.
- E4. With both Rhino versions open, requests went to the process the session was bound to and to no other:
  each process was inspected from inside after objects had been created in both, and each held its own
  object and not the other's.

Not established — this is a working staging on one profile, **not** evidence that Rook installs on Rhino 9:

- N1. First install on a machine that has never had Rook.
- N2. How Rhino 9 chooses which plug-in file to load. Two starts behaved differently [A7, A8]; several
  explanations are open [A10].
- N3. Why the companion's first three loads by plug-in id failed after staging, while one load by path
  worked and later starts load it unaided [A9].
- N4. Chat panel, RookVision, viewport capture, block tools, Chirp and RookBIM in Rhino 9.

The installed rook2 plug-in shares RookNative's plug-in id, so it was moved aside (not deleted); details and
the way back are in `artifacts\rhino9-gh2\deploy\README.md`. The staging script there is a campaign tool for
this machine, not the installer of slice S1; what it guarantees and how that is tested is in ledger row A11.

### 2.2 Grasshopper 2

Rhino 9 ships Grasshopper 1 and Grasshopper 2 as separate plug-ins. The findings that shape the design:

- G1. **GH2 runs without its editor** [LIVE C1, C5, C17]. It loaded in under 3 seconds with no window;
  documents were opened, solved, edited, undone, compared and saved unshown.
- G2. **Solving is asynchronous** [LIVE C6]. When there was work to do, `Start()` handed back an unfinished
  task (when there was none, a task already completed [C7]); the "about to start" event was raised on the calling thread and the solver's other lifecycle events on a thread-pool thread.
  Which thread a component's own code runs on was not observed.
  Blocking the UI thread on it can deadlock [DOC + STATIC C10; not reproduced].
- G3. **Rook does not control when solves happen** [LIVE C8]. Measured over two seconds each. Every row
  except the slider's recorded both the "about to start" and the "started" events, so that a start with
  nothing to compute is not mistaken for no start; the slider row counted "started" only (it was 1):

  | Action | What followed |
  |---|---|
  | `obj.Expire()` | no start event |
  | raw `Objects.Add` | no start event |
  | a whole submitted edit (drop a component, connect it, submit the record) | no start event; the component is left `Expired` and its output still shows the **old** data until someone solves |
  | `Solution.DelayedExpire(obj)` | a solution ran |
  | a slider value assigned | a solution ran |
  | `Undo()` and `Redo()` of that wired edit | a solution ran each time, and the output changed with it |
  | `Undo()` of an object nothing was connected to | "about to start" only: a start that found nothing to compute |
  | `Start()` with the solver switched off | the task comes back cancelled |

  "No start event" means neither event was seen within two seconds. It does not exclude a later start, nor
  a request that GH2 queued or turned away without raising an event (GH2 documents a separate request gate).
- G4. **A raw `Objects.Add` is invisible to GH2's bookkeeping** [LIVE C11]: no undo record, `Modified` stays
  false, the content hash stays stale until `Modify()` is called. A slider value change also leaves
  `Modified` false [LIVE C12]. Other raw edits were not measured; edits to custom values do call `Modify`
  [STATIC].
- G5. **Undo-aware edits give one named record — with limits** [LIVE C13, C14]. One action list gave one
  record that undid and redid exactly. But two consecutive renames of one object left a single undo node
  (the second record was merged into the first or dropped — not determined which), an empty batch gave
  none, and a batch that failed half-way left its first change with no record.
- G6. **Errors are not faults** [LIVE C20]. A script compile error and a script run-time exception both left
  the component "completed" with an error message; the run-time case put a `MissingData` value on the
  output, which flowed on downstream. Real faults are documented to keep the previous data [DOC C21]; none
  was produced in testing.
- G7. **Component type ids are fixed per binary** [C3]: 1,561 object types, names nearly unique. This is no
  different in kind from GH1 [C4]. What changes between builds is unknown.
- G8. **Files are ZIPs readable outside Rhino** [C18], and **solving a file runs code** — its scripts
  [LIVE C20], the scripts of the files it reads from, with their file writes [LIVE C22a], and third-party
  components [by construction; not run].
- G9. **A file can take data from another file, and the value is not stored in the consumer** [LIVE C22]. A
  provider file was saved without ever being solved, then rewritten with a different slider value while no
  document was open; the consumer, reopened alone, held no data until it was solved and then held the new
  value. Whether GH2 read the provider file when the consumer was opened or when it was solved was not
  measured. **Solving the consumer runs the provider's components** [LIVE C22a]: with a C# script between
  the provider's slider and its `Shout`, saved unsolved, the script had not run after the consumer was
  opened; at the first look after the consumer's solve task had completed it had run (it left a marker file
  on disk) and the consumer held its result. Whether the script ended before or after that task did was
  not measured. So the trust question for a file includes every file it reads from. Whether
  the whole provider is solved or only what the `Shout` needs, moves, re-solve when the provider changes
  under an open consumer, cycles and missing files are untested.
- G10. **GH2's own comparison finds structure, not values** [LIVE C15]; comparing two saved files at the
  archive level does find value changes [LIVE C16].
- G11. **GH2 ships its own LLM component** [C27] and McNeel ships an AI plug-in with twelve GH2 tools that
  place, wire, solve and read, and build no GH2 undo record [STATIC C28].
- G12. No project or workspace type was found in GH2's API [STATIC — an absence in the graph is a lead, not
  a finding]. The "Reference Cluster" command's handler is empty in this build [C23]; nothing more is
  claimed about linked clusters.

### 2.3 Rook's Grasshopper code today

All `/gh/*` routes are implemented in the C# companion (`GrasshopperHandler.cs`, 8,839 lines, plus the
bridge) and reach GH1 by reflection, using GH1-specific concepts — nick names, user text, `UndoUtil`,
`ExpireSolution`, references between parameters. GH2 has ids instead of references, immutable solution
state, an asynchronous solver and a different undo model. **GH2 support is a second implementation beside
the GH1 one.** Transport, targeting, result envelopes and tool profiles are shared. (The reviewer reached the
same conclusion from McNeel's source and Rook's handler.)

Two facts about the existing bridge that constrain the new one: the native callback returns through a
1 MiB response buffer, and the managed wrapper runs each operation inside a UI-thread delegate — which is
exactly where a GH2 solve must not be awaited.

## 3. What Rook has to change for GH2 competence

| # | Area | Change |
|---|---|---|
| R1 | Install | A Rhino 9 install path that works on a clean profile; companion loads on first start; Rhino 8 payloads kept |
| R2 | Bridge | A GH2 bridge behind RookNative's callback pattern, loaded only in Rhino 9, own route family and capability domain. Two separate steps were used in the probes: loading the GH2 plug-in (after which no component types were registered) and `LoadAllScopedPlugins` (after which 1,561 were). It is the second that loads component libraries, and GH2's documentation says its scope can include third-party and package-manager plug-ins; whether it does on a profile that has some is an S0 probe. The bridge states which plug-ins it loads and under which trust rule |
| R3 | Threading | Mutate and request the solve in one UI-thread hop, then leave the UI thread before waiting; read immutable state afterwards |
| R4 | Identity and epoch | Objects by `InstanceId`, types by IoId, documents by run-time `Identity` + Rhino process and document. Epoch checked at mutation time and invalidated by GH2 events, because the user, McNeel's tools and GH2 itself change the document |
| R5 | Editing | Batches through an action list; submit what was collected even on failure, or roll back; confirm the record Rook got is its own; never rely on a solve having or not having started |
| R6 | Vocabulary | Thirteen modifiers by GH2's names; three kinds of "panel"; presets; `Activity` / `Display` |
| R7 | Reading | Trees, twigs, nulls, meta data, run-time type; `MissingData` and error messages as "no result"; faulted, cancelled and expired objects flagged, their data withheld or marked stale; snapshots bounded in size |
| R8 | Discovery | Catalogue from `ObjectProxies` — metadata only, nothing instantiated. Port lists need an instance of the type, which runs that plug-in's constructor: done once per GH2 build for McNeel's shipped libraries and cached; for third-party types only under the trust policy (R12) |
| R9 | Knowledge | The GH1 store does not carry over as is. Candidates for a bridge: GH2's migration tables (to be enumerated, not estimated), the 231 shipped examples, the live catalogue |
| R10 | Documents | New / open / save / close without modal dialogs. **Before the first open**: file type checked (`.gh`/`.ghx` refused with the cause until migration is handled deliberately), plug-in requirements and the files it reads from other files listed from the archive, and the trust rule of R12 applied |
| R11 | Scripts, Chirp | GH2 script components; source re-templated; pins set explicitly. Position against GH2's own AI component decided, not assumed |
| R12 | Trust | Opening or solving a definition executes code, and so does instantiating a component type. Reading an archive executes none of it but must be bounded in bytes, entries, depth and work. Anything that runs needs a stated trust policy (section 6), in force from the first tool that opens a file |
| R13 | Upkeep | Per Rhino 9 update: rebuild and diff the graph **and** run the bridge's live tests on that build |

## 4. What GH2 opens up for large collections

Each item says what is proven and what is not. None is a commitment.

- **O1. A library index that needs no Rhino.** Proven: archives read out of process [C18]; object types,
  plug-in manifests, wires, values and authorship are in the file [observed]. To build: the index and its
  queries. Open: decoding of file-path items; format stability across builds.
- **O2. "Who depends on this file."** Proven: one file taking its value from another (not stored in the
  consumer), a provider's script executed on the consumer's behalf, the provider's
  filename stored in the consumer's archive, the list of names a file publishes, and a dependency graph
  holding one file pair for that consumer [LIVE C22]. GH2 walks upstream only; the reverse direction would
  be Rook's index, valid only within the folders it scanned. Open: relocation, cycles, missing providers,
  providers that are `.3dm` or text files.
- **O3. Unattended runs across a collection.** Proven: open, solve, read and save with no editor for single
  files [LIVE]. **Gated by R12**: this executes whatever the files contain.
- **O4. Edits that show what changed.** Proven: structural comparison of two documents; value comparison of
  two saved files [LIVE C15, C16]. Not proven: any comparison of *computed* results — that needs an
  independent read of outputs, with tolerances.
- **O5. One undo step per agent action.** Proven for the simple case; the limits in G5 have to be designed
  for.
- **O6. Plug-in health for a collection.** Proven: 229 of the 231 shipped examples carry a
  `Requirements.root` entry readable without Rhino; the other two (`Group.ghz`, `ThicknessDisplay.ghz`)
  carry an older `Plugins.txt` instead. An index has to read both forms and say "unknown" for a file with
  neither. Placeholders and package restore are documented, not run.
- **O7. GH1 → GH2 migration with checks.** Both Grasshoppers run in Rhino 9 and Rook can already drive GH1
  there [LIVE A6]. GH2's migration path needs GH1 loaded and raises a dialog [STATIC C24]; its coverage is
  not enumerated. A survey comes before any promise.
- **O8. Restructuring** (split a definition into files joined by published names, find duplicate clusters,
  snippets from recipes). Rests on O2 and on mechanisms seen only statically.
- **O9. Regenerable models through bake identity.** Documented [C26]; whether Rhino object ids survive an
  update is untested, so idempotence cannot be promised yet.
- **O10. Meta data as the hand-off** between definitions, Rhino objects and RookBIM. Documented, not exercised.

## 5. Decisions

### D1. Code base — decided: Rook `main`

The owner's words, relayed 2026-11-22: "we would like to get Rook working in Rhino 9 and leave rook2 alone
for now." The `rook2` repository is not touched.

### D2. How Rook talks to GH2 — decided 2026-11-22: A, a separate typed bridge assembly

- **A (recommended).** A net8.0 assembly referencing `Grasshopper2.dll`, loaded lazily and only in Rhino 9,
  behind the existing callback bridge. Typed code against a large, generic, asynchronous API is shorter and
  fails at compile time when the API moves. Reflection only at the optional-load boundary.
- **B.** Reflection throughout, like the GH1 handler. No build dependency on a moving API, but a second
  large string-bound handler whose breakages show up only at run time.
- **C.** Drive McNeel's `g2_*` tools. Their edits record no GH2 undo and expose none of section 4; useful as
  a reference and a coexistence target, not as the foundation.

### D3. How the tools appear — decided 2026-11-22: A, a parallel `gh2_*` family

- **A (recommended).** Same verbs and shapes as the GH1 tools, separate names. Existing `gh_*` callers keep
  working, and which engine acts is explicit when both canvases exist.
- **B.** One `gh_*` family with a required `engine` argument.
- **C.** `gh_*` acts on whichever canvas is active — rejected: a silent switch.

The reviewer independently recommended A for both.

## 6. Boundaries that must be stated before building

- **B1. Trust.** Three levels, each with its own rule:
  - *Reading an archive* (index, manifest, comparison of saved files) runs no code from the definition. It
    is still input from outside: reads are limited in bytes, entry count, nesting depth and total work, and
    a file over a limit is reported, not half-read. (The research reader used so far has no such limits.)
  - *Instantiating a component type* runs that plug-in's constructor. Allowed for McNeel's shipped
    libraries; for anything else only under the policy below.
  - *Opening, solving or migrating a definition* runs scripts, third-party components and the files it
    reads, and may write files — observed: one solve of a consumer ran a script in its provider file, which
    wrote to disk [LIVE C22a]. From the first tool that opens a file (slice S2): the file's type, its
    plug-in requirements and the files it depends on are read **from the archive, by Rook's own bounded
    reader** — not by asking GH2 for its dependency graph, which McNeel documents as loading the files —
    and the open is refused unless the file and everything it reads from, followed transitively, lie under
    roots the user has named as trusted. A dependency written in a form the reader does not know is a
    refusal, not a pass. The file is checked again at the moment it is opened (it may have changed since
    it was inspected).
  - *Loading GH2's component libraries* (the scoped plug-in load, a step after loading GH2 itself) may bring
    in third-party plug-ins if the profile has them [DOC; not observed — S0]. Listing component metadata
    afterwards cannot undo that. The bridge loads McNeel's shipped libraries by default and anything else
    only under the same policy.
  A trusted root says which definitions may be **run**. It does not confine what their scripts then read or
  write. Every route that opens, solves or instantiates is therefore kept out of the MCP `readonly` profile.
  Before any **unattended** run across a folder, in addition: save-to-copy only, resource and time limits,
  and tests with a missing plug-in, a reference outside the root, a cancellation, and a file whose solve
  writes output.
- **B2. Release target.** First target: Windows, standalone Rhino 9, on the CoreCLR builds actually tested.
  Rhino.Inside.Revit and macOS are separate decisions with their own host tests. Rhino 8 behaviour and its
  `net48` payloads stay as they are.
- **B3. Licence — the owner's call.** The graph is built by reading McNeel's assemblies at IL level; an
  offline index could be built on `GrasshopperIO.dll` or on Rook's own reader of the format. McNeel's SDK
  licence is permissive; the Rhino 9 EULA restricts disassembly and redistribution. Which grant covers
  which use should be settled before the graph becomes a standing tool or an index ships.
- **B4. Evidence.** Every claim in a design or a report cites the ledger. A proof must include an observation
  the code under test did not produce (an in-process read, a second parser, a hand-written expectation).
  For each claim a design rests on, the ledger names one plausible wrong explanation and the observation
  that tells the two apart (ledger section E); a claim without one is marked as not separated. Tests are
  shown able to fail, by breaking the thing they test. Live results are kept as files with the build, the
  process and the hash of the probe script they came from.

## 7. Proposed slices (assuming D2-A and D3-A)

Each slice ends in something that runs on Rhino 9 and is checked against an independent observation.

| # | Slice | Outcome | Check |
|---|---|---|---|
| S0 | Open questions | Probes for what later slices depend on: how a dependency on another file is written in the archive (needed by S2's check before anything is opened); which plug-ins a GH2 load brings in on a profile that has third-party ones; thread affinity of edits and the thread a component runs on; events raised by user and RhinoAI edits (the epoch of R4); whether merged undo records keep Rook's or the other party's edit (R5); which solution a receipt belongs to after a cancellation or a superseding solve; a real fault and its stale data; a moved dependency; bake update; scripted `GH2` options | Saved probe outputs, each naming the wrong explanation it rules out; ledger rows moved from DOC/STATIC to LIVE or struck out |
| S1 | Rook installs on Rhino 9 | Installer handles Rhino 9; companion loads on first start; Rhino 8 unchanged | Clean-profile runs of: Rhino 9 only, side by side, first launch, repair, upgrade, uninstall, a profile with the rook2 plug-in. **In each run that leaves Rook installed, against the process just started: a ping bound to its process id, one typed create read back from inside that process, and the GH1 slider-to-panel check** — plug-in records with the right paths are not enough (the companion once failed to load with the records in place). After an uninstall: Rook is absent from the host it was removed from, and the same positive checks pass on any host meant to keep it. Plug-in records captured before and after |
| S2 | Bridge skeleton with identity | Typed bridge loaded on demand; `gh2_status`; headless GH2 load with a stated plug-in scope; **a bounded, archive-only reader for the file type, both manifest forms and the dependencies (it is this slice's prerequisite, not S7's); document new/open/close with the open-time checks of R10 and B1; document identity, epoch, and detection of edits made by others**; asynchronous solve contract; the whole path Python tool → native route → managed callback → GH2 exercised | `gh2_status` live, also on a profile holding a third-party GH2 plug-in; epoch changes when the user or RhinoAI edits; two-host targeting; fault-injection test of "never wait on the UI thread"; refusals tested with a `.gh` file, a file outside the trusted roots, a file needing a missing plug-in, a file reading a provider outside the roots, a provider that itself reads a file outside the roots, a dependency in an unknown form, an oversized archive, and a file changed between inspection and open — each refused before anything is opened. "Not opened" is shown at GH2's own boundary — no call into GH2's file opening, no new document in GH2's list — not only by a marker script that did not run, since a file can be opened without its scripts running |
| S3 | Read | `gh2_snapshot`, `gh2_library` (metadata only; port lists from the per-build cache of R8), `gh2_errors`, `gh2_inspect_output`, bounded in size; unreadable parameters reported, not skipped | Snapshots of the 231 examples agree with Rook's separate archive reader on objects, ids and wire **counts and endpoints**; `gh2_library` shown to instantiate nothing |
| S4 | Write | `gh2_edit` as an undo-aware batch with a settle receipt bound to the document and solution actually observed; `gh2_undo`; partial failure handled; retry-safe | After edit, undo and redo: object ids, wires, values and modifiers read back independently and compared — not the hash alone. Cases: mid-batch failure, a user edit in between, merged records, no-op, solver off, timeout, superseded solve |
| S5 | Documents | Save, save-copy, placeholders for missing plug-ins | Every example opened and saved with no dialog; reopened file equals the original structurally |
| S6 | Knowledge | Catalogue-backed component notes keyed by IoId and build; GH1→GH2 component and port map **enumerated** from GH2's tables; skills updated | A baseline model builds three reference definitions on GH2 from the store alone |
| S7 | Collection index | Out-of-Rhino index and queries (O1, O2, O6) built on S2's bounded reader — archive reads only | Answers checked against GH2 opened by hand on a real folder; an oversized and a deeply nested archive are reported, not read |
| S8 | Collection runs | Batch open/solve/compare under the trust policy of B1 (O3, O4) | The B1 test cases; a deliberate break in one file is found and attributed |
| S9 | Scripts and Chirp | GH2 script components; Chirp on GH2 | A cascade solving on GH2 |
| S10 | Migration assistant | Survey first, then convert and compare typed outputs with stated tolerances | Three GH1 definitions; leftovers hosted by GH1 reported as such |
| S11 | McNeel's panel | Optional registration of Rook inside McNeel's AI panel | Rook's tools usable from that panel |

Order: S0 and S1 first (S1 can ship alone as "Rook runs on Rhino 9" once its clean-profile checks pass);
then S2 → S3 → S4 → S5; S7 follows S2 (it reuses S2's reader) and needs no Rhino. B1's open-time rule is
written before S2 (its first tool opens files); its unattended-run rules before S8.

## 8. Not in this campaign

- Changing the GH1 tools.
- A workspace file format of Rook's own, until S7 shows what an index needs.
- Anything that depends on linked clusters.
- Building on the `rook2` repository.

## 9. Risks

- K1. GH2 is still changing; McNeel's own AI plug-in runs against a newer GH2 than it was built with.
  Typed bridge, graph diff and live tests per build (R13).
- K2. The threading contract is partly inferred. S0 and S2 test it before anything depends on it.
- K3. Rook cannot control when GH2 solves (G3) or who else edits (R4). Receipts must name the solution and
  document they observed.
- K4. Two of Rook's edits can end up as one undo node, and a failed batch leaves changes with no record
  (G5). Whether the one node holds both edits or only the first is not known yet (S0).
- K5. A second tool family doubles what the model sees; profiles and the capability index hide what is unused.
- K6. The first-install path on Rhino 9 is not understood (N1–N3).

## 10. What changed

**Revision 3** (after the second review, `review\astra-round2-review.md`). The trust and file checks moved
from slice S5 to S2, where the first file is opened; component discovery no longer instantiates third-party
types unasked; "archive reads are safe on any input" became bounded reads; S1's check now requires the
functional tests, not plug-in records. The solver table (G3) was re-measured with both start events, because
the first table could not tell "no start" from "a start with nothing to compute" — one row changed (undo of
an unconnected object does request a start). G4 was narrowed to the one raw edit measured. G9 and O2 now
rest on a cold reopen against a rewritten provider, and on a further probe showing that solving a consumer
executes a script in its provider file (which is why B1 counts a file's dependencies as part of the file). O6 names the two shipped files with the older manifest
form. One claim had been written without a test: that a script component's pins ignore the `RunScript`
signature. It is now tested with a different signature — the pins stayed `X`, `Y` and `A` and the script
failed to compile. That supports the claim for the two signatures tried, no further (ledger C19).

A third review (`review\astra-round3-review.md`) then narrowed several statements to what was measured:
lifecycle events, not component code, were seen on a pool thread (G2); "no start requested" became "no
start event" (G3); two renames leaving one undo node is not proof of merging (G5); when the provider file is
read was not measured, only that its value is not stored in the consumer (G9); one empty command handler
is not evidence about linked clusters in general (G12). It also moved the bounded archive reader into S2,
added the plug-in scope of a GH2 load to the trust boundary, and listed four requirements whose
distinguishing probes do not exist yet (now in S0). A fourth, narrow review
(`review\astra-round4-review.md`) removed the remaining over-statements it found: what `Start()` returns
depends on whether there is work; the slider row counted one event only; the script's end was not timed
against the task's; third-party loading belongs to the scoped plug-in load and is documented, not
observed; and "refused before anything is opened" has to be shown at GH2's boundary.

**Revision 2** (after the first review). Revision 1 said Rook "works" in Rhino 9 where the evidence showed "loads"; presented one start-up as a rule
about Rhino 9; said nothing solves by itself; promised one exact undo step per edit; proposed to verify undo
with a hash already known to go stale; called type ids a difference from GH1; and placed document identity
after read and write. It also rested on a call graph that mis-attributed some overloads and on rollback
scripts that could delete more than they staged. The review is in `artifacts\rhino9-gh2\review\`; the
corrections, each with its evidence, are in `artifacts\rhino9-gh2\claims-ledger.md` and at the end of
`artifacts\rhino9-gh2\README.md`.
