# Rook on Grasshopper 2 — foundation design

**Status (2026-11-22): design, revision 2, awaiting the owner's approval.** Nothing here is built. No plan is
written until the owner approves this document.

Revision 1 (kept beside this file as `…-foundation-design.rev1.md`) was read by a fresh reviewer as a builder,
by a second agent, and then by Astra (`artifacts\rhino9-gh2\review\astra-round5-review.md`). Astra judged it
not fit for approval and named the cause: **one result was being used for two purposes.** What a reader can
see in a file's bytes is a set of facts. Permission to open or solve needs more than those facts. Revision 2
separates the two, states the limits of the guarantee, and narrows the first plan. Section 12 lists what
changed and maps each of Astra's findings to where it is answered.

**What this document covers.** The parts the rest of the GH2 campaign stands on: Rook's own reader of GH2
files; how Rook decides whether an open or a solve may go ahead; the project index; how documents are
identified; how this meets GraphRoots; the order of work. It designs step 1a in detail and fixes the
contracts later steps must honour. Step 3 and steps 4a, 4b and 4c are each planned after the step before them
has reported.

**How it relates to the earlier documents.**
- `2026-11-21-rhino9-gh2-campaign-proposal.md` (revision 3, reviewed four times by Astra): its findings
  (G1–G12), requirements (R1–R13) and boundaries (B1–B4) **stay in force** except where section 9 says
  otherwise. Its slice order is replaced by section 7 here.
- `2026-11-22-rhino9-gh2-project-graph-design-draft.md`: the record of the discussion and of the owner's words.
- `artifacts\rhino9-gh2\claims-ledger.md`: the evidence. New static evidence for this design is in
  `artifacts\rhino9-gh2\research\archive-dependency-peek\`, each output beside the script that produced it.

Evidence tags: **[LIVE]** observed in a running Rhino 9, output saved · **[STATIC]** read from files,
assemblies or documentation without running the thing — what the code can do, not what it did ·
**[PUBLIC]** read from public web pages on 2026-11-22 · **[CALL]** a choice Claude made in writing this; the
owner can change it.

---

## 1. Intent

GH2 lets one definition read named values from another file, records the plug-ins a file needs, runs without
its editor, and reports results in a structured way. The owner reads this as a move toward a modular codebase
and wants Rook built to support and use it:

> "I wanted to see if you agree that the devs are shifting to a modular codebase architecture, and my desire
> is to build Rook so that it fully supports and leverages that."

Two observations make this a foundation question:

- In one test, **solving a file ran a script that lives in the file it reads from** [LIVE, ledger C22a — one
  provider, one script, one value]. So whether a file may be solved is a question about more than that file.
- In one decoded file, **the link to the provider is written in the consumer's bytes** — the stored paths,
  the slot and the active-slot setting [STATIC, `dependency-bytes.out.txt`]. So some of that question can be
  answered by reading, without running anything.

Neither shows that *everything* a file can pull in is visible in its bytes. This design does not assume it is.

The owner also decided that Rook becomes a contributor to GraphRoots, and of what kind:

> "Rook should become a contributor there. I know the devs that at the core of that project."
> "yes, a working contribution, that is what we want, and we want to balance a functional, shareable
> contribution with what is best for Rook."

## 2. Goals, non-goals, anti-goals

**Goals**
- **G-1.** Rook reads a GH2 file without Rhino and without running anything, within fixed limits, and reports
  what the file declares: what it publishes, what it reads and from where, what it nests, which plug-ins it
  names — and what in it Rook could not see into.
- **G-2.** Every operation Rook's **GH2 routes** carry out that opens a file or can cause a solve is admitted
  first (section 5.6). Admission is decided in the bridge, so it applies to whichever caller reaches those
  routes — MCP tools, Rook's agents, the chat panel.
- **G-2a. The limit of G-2, stated.** Rook also has routes that run caller-supplied code or commands inside
  Rhino (`rhino_execute`, `rhino_command`). Code run that way can call GH2 directly and can write any file the
  user can, the trusted-roots file included. Admission does not cover them [STATIC: the campaign's own probes
  open GH2 files this way]. So: under a capability profile that leaves those routes out, admission is a
  boundary; with them present, it protects a caller that is trying to do the right thing from a file that is
  not what it seems, and no more. Rook says which applies.
- **G-3.** Rook answers questions about a folder of definitions as a whole — above all "which files in this
  folder read from this file?". GH2's own dependency graph starts from a document and walks to what that
  document reads; no folder-wide reverse view was found in it [STATIC].
- **G-4.** A single file with no project works with no extra ceremony.
- **G-5.** The reader Rook runs is written so it can be offered to GraphRoots as it stands. Whether GraphRoots
  takes it, or prefers a wrapper of McNeel's library as in their GH1 importer, is theirs and the owner's.
- **G-6.** Every format rule Rook relies on names a file that shows it: one written through GH2's public
  interface, or one McNeel ships. Anyone with Rhino 9 can check it.

**Non-goals (this design)**
- The read and write tools (`gh2_snapshot`, `gh2_edit`, …). Their requirements stay as in revision 3; designed
  in step 4a.
- The GH2 knowledge store, and how learned notes bind to files (section 5.8 says only what must not be done).
- Reading Grasshopper 1 files, migration, scripts, Chirp, McNeel's AI panel.
- A project or workspace file format of Rook's own.
- Any change to the GH1 tools, to Rook on Rhino 8, or to which routes Rook exposes today.

**Anti-goals — these would make it a failure even if it works**
- **X-1.** A claim of protection wider than what is enforced.
- **X-2.** A reader that can be crashed or exhausted by a crafted file — or that passes a file which then
  exhausts GH2.
- **X-3.** A reader that guesses: something it does not understand treated as "nothing there".
- **X-4.** Two readers that can give different answers for the same bytes without a test failing.
- **X-5.** A private graph schema that GraphRoots would have to be translated into later.
- **X-6.** Shipping McNeel's library, or text taken from McNeel's compiled code.
- **X-7.** Saying anything about provenance that is not true.

## 3. Constraints

- Build on Rook `main`; never touch the `rook2` repository. Rhino 8 with Rook 1.8.0 keeps working.
- D2 and D3 (owner, 2026-11-22): a separate typed GH2 bridge assembly loaded only in Rhino 9; a parallel
  `gh2_*` tool family.
- Rook's agents and chat panel call Rhino over local HTTP and do not pass through the MCP server
  (`CLAUDE.md`). A rule enforced only in the MCP server is not enforced.
- No new dependency inside RookNative or the net48 companion. The Python reader uses the standard library only.
- No McNeel binary is copied or shipped. `artifacts\rhino9-gh2\` stays local and git-ignored.
- Evidence rule B4 of revision 3: a proof includes an observation the code under test did not produce, and
  tests are shown able to fail.
- Nothing is posted, signed or sent to GraphRoots or McNeel except by the owner.

## 4. Approaches

| | A1. Wrap McNeel's library | A2. One Python reader | A3. GraphRoots as Rook's store | **A4. Own bounded reader, two languages (chosen)** |
|---|---|---|---|---|
| Reads files with | `GrasshopperIO.dll` from the user's Rhino 9 | Rook's parser | As A1 | Rook's parser, in C# and Python, from one written description |
| Limits on crafted files | None visible in its read methods | If built in | None | Designed in; shown by tests, not assumed |
| Where admission can run | A child process per check | Python only — HTTP callers skip it | — | In the bridge |
| Needs | The user's Rhino 9 install and a .NET runtime | Nothing | A .NET 10 service | Index: nothing. Admission: runs where the open happens |
| Offered to GraphRoots | The same wrapper | A second reader, later | Reader and a storage backend | The C# reader |
| Main cost | Process isolation, runtime shipping | Admission cannot live there | An unmerged upstream change | The GH2-aware part exists twice |

A1: McNeel's library copies a whole archive entry into memory and takes item and node counts from the file;
no size, count or depth limit appears in the calls its read methods make [STATIC,
`grasshopperio-read-bounds.out.txt`]. It does read a `.ghz` in a plain .NET process [ledger C18]. A2 fell on
the constraint about HTTP callers. A3 stays possible later.

The owner chose A4 on 2026-11-22 ("with this I think we're on the same page and we can start the design
document"), having said "We want our own, better reader, if needed". The second agent proposed the two-language
split; Claude added that admission must run in the bridge.

That A4 is safe, and that its two readers agree, are **targets its acceptance tests have to show** (5.4), not
properties it has by being chosen.

## 5. Design

### 5.1 The central distinction

| | **Inspection** | **Admission** |
|---|---|---|
| What it is | A statement of facts: what these bytes, or this open document, declare | A decision: may this one operation go ahead |
| Made by | R1 or R2 from a file's bytes; the bridge from a live document | The bridge only |
| Depends on | The bytes, or the live document — nothing else | An inspection of exactly what the operation will act on; the trust rule; the plug-ins loaded in this Rhino; an account of what could not be seen |
| Lasts | As long as the bytes do | One operation, at one state of the document |
| Says "I could not see into X" | Yes, as a fact | Decides what that means: refuse, or go ahead and say so |
| Used by | The index; admission; GraphRoots export | Open, and every operation that can cause a solve |

An inspection is never a permission. The index is built on inspections alone and never says a file is safe.

### 5.2 The parts

| Part | Language | Runs | Purpose | Ships with Rook |
|---|---|---|---|---|
| **Format description** | prose | — | The rules of the `.ghz` container and of the GH2 objects Rook reads, each tied to a witness file | Subject to PL-6 |
| **Fixture generator** | Python, inside Rhino 9 | Developer machine | Writes `.ghz` files through GH2's public interface; reopens each and records what GH2 itself reports | Script yes |
| **Fixtures** | `.ghz` + record | Tests | The observable ground for every rule | Subject to PL-6 |
| **Examined-types table** | data, per GH2 build | Both readers, the bridge | For each McNeel component type: what locations it declares and where | Yes |
| **R1. C# reader** | C#, net8.0, no dependencies, no Rhino reference | Its own tests; inside the bridge | File inspection for admission; offered to GraphRoots | Yes |
| **R2. Python reader** | Python, standard library | Rook's Python runtime, no Rhino | File inspection for the index | Yes |
| **R3. Oracle** | McNeel's `GrasshopperIO` and GH2 itself | Developer machine, known-good fixtures only | Independent answers to compare R1 and R2 against | No |
| **Inspection result** | JSON, one schema | — | What an inspection says; the contract R1, R2 and the bridge's live inspection share | Schema yes |
| **Trusted roots** | one JSON file | Read by the bridge and by Python | Which folders' definitions may be run | Made on the user's machine |
| **Project index** | SQLite per project | Rook's Python runtime | Scans of a folder: files, declared facts, predicted links | Made on the user's machine |

R1 is a library on its own, with its own tests, that the bridge then references. It can be built, tested and
offered without Rhino.

### 5.3 The format description, the fixtures, and the examined-types table

- **F-1. Generated fixtures.** The generator writes files only through GH2's public interface, inside Rhino 9.
  For each file it records two things: what it set, and what GH2 reports after **reopening** the saved file.
  Where the two differ, both are kept; the difference is a finding, and the reopened value is the expectation.
- **F-2. Three classes of test file**, kept apart:
  - *Positive* — a generated or shipped file that shows a form. A reader must read it and report what F-1
    recorded.
  - *Negative* — a file built byte by byte to break one rule. A reader must refuse it with the named cause.
  - *Unsupported* — a form known or suspected to exist for which no positive file could be obtained. The
    description lists it; a reader must refuse it.
- **F-3. Positive coverage sought in step 1a:** every value type of the container; a path item with absolute
  only, relative only, both, and with the two forms pointing at different existing files; a `Listen` with each
  file slot filled, each active-slot setting, and no file; a `Shout` plain and with file streaming and backup
  set; "Data From File" with each source; "Data To File" with a target; an image sampler with a stored image
  location; `Listen` and `Shout` at a cluster boundary; a cluster, a cluster in a cluster, two clusters
  sharing one inner document; a `Listen` with a file inside a cluster; each plug-in manifest form, both, and
  neither; non-ASCII names and paths; an empty document; the same definitions saved with every content
  option GH2's save offers. Whatever cannot be produced moves to *unsupported*.
- **F-4. Files as users have them.** The owner saves six files by hand in GH2's editor (agreed 2026-11-22;
  checklist in the appendix). The 231 shipped examples are a corpus where Rhino 9 is installed, read in place,
  never copied; tests that need them are skipped visibly where they are absent. One of them, `Group.ghz`, is
  written in format version 1, and two carry the older plug-in manifest [STATIC, `astra-round5-check.out.txt`;
  ledger C30] — real witnesses for forms the current writer may not produce.
- **F-5. Every rule names its witness** and its class: a generated file, or a shipped file. Each rule is
  shown by *controlled variation* where it can be — two files that differ in the one thing the rule is about.
  A rule with no witness is not a rule; the form is unsupported.
- **F-6. The examined-types table.** For a given GH2 build, every component type McNeel ships is put in one
  class:
  1. declares no location;
  2. declares a location in named stored fields — with the fields, and whether it is read or written;
  3. takes a path as ordinary input data;
  4. runs user code (script components).
  The starting inventory, by effect [STATIC, `astra-round5-check.out.txt`, `astra-round5-check2.out.txt` —
  found by searching for file calls; an absence there is a lead, not proof]:

  | Effect | Type | Where the location is stored |
  |---|---|---|
  | Brings in another definition | `Listen` | Four indexed path items plus an active-slot number |
  | Reads a declared file | "Data From File" | Stored settings: an active slot and three sources. Reaches GH1 interop, whose first use loads the GH1 plug-in |
  | Reads a declared location | Image sampler | A stored setting holding an address |
  | Writes a declared file | `Shout` with streaming | Stored settings: path, on/off, backup (backup moves an existing file) |
  | Writes a declared file | "Data To File" | Stored settings: path, overwrite |
  | Path arrives as input | Read 3dm, Read Text, Import Coordinates, Write Text, Export Coordinates | Not in the type's own settings |

  For classes 2 and 4 the table also fixes the **complete list of stored field names** the type has in that
  build. Step 1a turns this inventory into the table, checks each row against a fixture, and extends it to
  all shipped types. Operations other than open and solve have their own stored locations (a document's
  backup folder, an animation's output folder); those belong to 4a's save and animation work.

### 5.4 The reader

Both readers implement the same layers and produce the same inspection result.

**Layer 1 — archive.** A `.ghz` is a zip.
- Before the entry list is built, the reader reads the zip's own end record and checks the declared number
  of entries and directory size against limits. A zip library that materialises a huge directory is never
  handed one.
- Every entry counts toward the entry limit. Duplicate entry names — exact, or differing only in case or
  separator — are a refusal. So is a name that is absolute or climbs out of the archive.
- **Every entry is expanded and counted**, including those the reader has no use for, because GH2's open reads
  the whole archive without a filter [STATIC, `astra-round5-check.out.txt`]. The total actually decompressed
  across all entries is bounded. A file that passes Rook's reader must not be one that then exhausts GH2.
- Node entries are those ending `.root` or `.data`. The description lists which are known (`Document.root`,
  `Requirements.root`; across the shipped examples there is no other [STATIC]). An unlisted node entry is a
  refusal.

**Layer 2 — node tree.** A node entry is a tree of named, indexed nodes holding named, indexed items of one of
17 value types [STATIC list; layout to be shown by witnesses]. The reader:
- checks a depth counter before descending; never allocates from a count before checking it against a limit
  and against the bytes remaining; rejects negative counts;
- refuses duplicate child nodes or items with the same name and index within one node;
- decodes text strictly — invalid UTF-8 is a refusal;
- treats the "serialisable object" type as opaque: length and SHA-256, never deserialised;
- skips large arrays without holding them, still counting them as work;
- requires every byte of the entry to be consumed.

**Layer 3 — GH2 objects.** For the document and each nested cluster document, in file order:
- every object's instance id and type id;
- for an object whose type is in the **examined-types table**: the fields the table names. Its stored field
  names must be **exactly** the list the table has. An unexpected field in an examined type is a refusal — a
  new slot or setting is not skipped;
- for an object whose type is not in the table: nothing is read from it, and it is reported as **unexamined**,
  with its type id and count. It is not refused by the reader, and not treated as declaring nothing;
- plug-in manifests in either form, as declared; both present and disagreeing is reported as such;
- a cluster's inner document; a reference to a shared inner document resolves only by the rule step 1a
  measures (GH2 looks for an *earlier* document [STATIC, a method name only]); unresolved or ambiguous is a
  refusal. A shared document appears once in the result; every reference to it counts toward the work limit.

**Limits.** One table of constants, identical in both readers: archive size; declared and actual entry count;
directory size; bytes decompressed per entry and in total; node depth; total nodes; total items; string
length; array length; cluster nesting; references to shared documents; total work. For a check that follows
other files (5.6) there is also a budget for the whole operation: files, total bytes, open handles, time.
Exceeding one is a refusal naming it. Values are set in step 3 from measured maxima with a stated margin.

**Refusals.** Reading gives a complete inspection result or a refusal with a code and a plain cause. Never a
partial result.

**The inspection result** is a function of the bytes alone.
- It holds what the file declares, in file order, and nothing that depends on where the file is.
- Canonical form: JSON by RFC 8785 (key order, string escaping). Arrays keep file order. Integers only;
  floating-point and other non-integer values as the hexadecimal of their stored bytes; binary values as
  length plus SHA-256 [CALL].
- Every successful result contains the same required sections: `archive`, `objects`, `declared` (the examined
  fields), `unexamined`, `manifests`. A result missing one is invalid. The later `structure` section (ports,
  wires, groups) is separate and named when present.
- The bridge's **live inspection** (5.6) produces the same `objects`, `declared` and `unexamined` sections
  from an open document, marked as live.

**Acceptance for the readers (step 3).** Each test is listed with what it must not be able to hide.

| # | Test | Must also catch |
|---|---|---|
| T-1 | R1 and R2 give byte-identical results, with the full set of required sections, on every positive file | Both omitting the same thing — so T-2 and T-3 are required beside it, not instead |
| T-2 | `declared` equals what GH2 reported on reopening each generated fixture (F-1) | A setter that did not take, or a value GH2 normalised — the expectation is the reopened value, and differences are kept as cases |
| T-3 | The node tree equals McNeel's library's reading; **and** per object, the slots, names and settings equal GH2's live view of the reopened fixture; **and** for provider/consumer fixtures, the provider GH2 actually used after a solve equals the one predicted | Agreeing on the tree while attributing a slot to the wrong object, or resolving the wrong shared cluster |
| T-4 | Each limit: a file just under is read, a file just over is refused with that cause. Combined cases. Peak memory and time measured in a bounded worker. A small archive with one huge skipped entry | Limits that hold singly and fail together; a limit that refuses valid files; work passed on to GH2 |
| T-5 | Named defects, each with the assertion expected to fail: a declared field dropped; first versus last of a duplicate; a shared reference bound to the wrong document; a limit off by one; an examined type's extra field skipped | Mutations that only break something conspicuous |
| T-6 | A corpus and the supported format versions **fixed before the run**. Every positive file is read, with spot checks of meaning against GH2. Refused and waived files are reported separately from passes | Success with incomplete facts; quietly excluding a version |
| TR-4 | The containment rule (5.5), compared with what the operating system resolves, including a missing leaf under a junction, a directory swapped between check and use, and case-sensitive folders | Two implementations sharing one wrong answer |

### 5.5 Identity, and trusted roots

**Three keys, never one.** A GH2 file stores no identity of its own: `Document.Identity` is documented as
made when the document is created in memory and not written to disk [STATIC].

| Key | Identifies | Made of | Lasts |
|---|---|---|---|
| **Live key** | A document open in one Rhino now | Rook's identity for the Rhino process, the Rhino document (revision 3, R4), and GH2's run-time `Identity` | Until the document closes |
| **Locator** | Where a file is | The final real path; inside a project also the project id and relative path | Until the file moves. For finding things, **never an identity** |
| **Content key** | Exactly these bytes | SHA-256. Also GraphRoots' `VersionId` — UUID5 of the same bytes in their file namespace [STATIC, `LoaderContext.cs`] | For those bytes |

What is deliberately **not** here: a durable identity for "this definition, across edits, renames and
copies". Neither a path nor equal bytes can decide whether a file is the same design or a copy — the October
contracts say so (`CONTRACTS.md`, identity rules 3 and 6) and this design does not pretend otherwise. Anything
that must outlive an edit — a learned note, an accepted link — needs a binding with its own life, kept outside
the rebuildable index. That is designed with the step that first needs it.

**Trusted roots**
- **TR-1.** One file holds the list: `%LOCALAPPDATA%\Rook\gh2\trusted-roots.json` [CALL]. The bridge and
  Python both read it; neither keeps a list of its own.
- **TR-2.** No GH2 route and no typed tool writes this file. The user changes it, in Rook's panel or by hand.
  A read-only tool reports the roots and, for a refused path, the cause and the next step. (Code run through
  the execution routes of G-2a can write it; that is part of G-2a's limit, not an exception to this rule.)
- **TR-3.** Containment is decided on real paths. For a path that exists: its final path, taken **from an
  open handle** on it, lies inside the root's final path, segment by segment. For a path that does not exist:
  the deepest existing ancestor is resolved the same way and the remaining segments are appended — never a
  purely textual comparison, because a missing leaf under a junction lands wherever the junction points.
- **TR-4.** The rule has shared test cases run against both implementations and against the operating
  system's own answer (5.4, last row).
- **TR-5.** A trusted root means: definitions inside it may be run. It is trust **by location**, and so trust
  in whoever can write there. It does not confine what scripts or third-party components then read or write.
- **TR-6.** A project is not a trusted root. Indexing only reads; opening needs a trusted root.

### 5.6 Admission (in the bridge)

**When.** Before the bridge calls GH2's open; and before any operation through Rook's GH2 routes that can
cause a solve — an explicit solve, and any edit, since some edits start a solve by themselves [LIVE, ledger
C8]. Admission of an open document is tied to the document's state (revision 3's epoch, R4): any change by
anyone ends it, and the next such operation is admitted afresh.

**What is inspected.**
- *A file about to be opened:* R1 on the file's bytes, read through a handle the bridge holds.
- *An open document:* the **live document**, through GH2's typed interface — the objects as they are now, not
  the file they were loaded from. A saved file that has been edited since, a document the user opened by
  hand, and an unsaved document are all inspected this way. A document Rook cannot inspect live is refused.
- *Every provider definition reached:* R1 on that file's bytes, and so on down.

**The rule.** An operation is admitted only if all of these hold:

1. **Location.** The file to open is a `.ghz` under a trusted root. (`.gh` and `.ghx` are refused until
   migration is handled deliberately — revision 3, R10. An unsaved document has no location; its declared
   locations are still checked, and a relative one that cannot be resolved is a refusal.)
2. **Every object is accounted for.** Each object's type id is in the catalogue of plug-ins the bridge has
   loaded under its stated rule (revision 3, R2); the bridge finishes that load before the first admission,
   since GH2 registers no types until its libraries are loaded [LIVE]. Then, by who owns the type in that
   catalogue — not by what the file's manifest says:
   - a McNeel type in the examined-types table: its declared locations are checked (item 3);
   - a McNeel type **not** in the table: **refused** — Rook has not been qualified for something in this GH2
     build, and it may be a new way of bringing in a file;
   - a script component or a third-party type: admitted under the location rule, and **named in the receipt**
     as content whose file access Rook cannot see [CALL];
   - a type the loaded catalogue does not have: refused as a plug-in that is not loaded, distinguishing
     "installed but outside the bridge's rule" from "not installed".
3. **Every declared location is under a trusted root** (TR-3), in the document and in every nested cluster,
   active or not:
   - `Listen` file slots, in both stored forms — the absolute path, and the relative path resolved against
     the folder of the file that holds it. GH2 documents that it prefers a relative form that exists, then an
     absolute one [STATIC, documentation text]; both are checked wherever they point, existing or not, because
     a file appearing at either place would be used.
   - "Data From File" sources, the `Shout` streaming path (whether streaming is on or not), the "Data To
     File" target, and a stored image location that is a file path. A stored location that is a web address
     is refused [CALL].
4. **Providers.** A `Listen` target that exists and is a `.ghz` is inspected and must itself satisfy 1 to 4. A
   `.gh` or `.ghx` target is refused. Other file types are end points. A set of visited real paths ends
   cycles; the operation budget ends runaway chains.
   - A target that does **not** exist does not by itself refuse the operation [CALL]. One of the two stored
     forms is normally missing on any machine but the author's, and a file with a broken link has to be
     openable to be repaired. It is reported in the receipt.

**Holding the inputs still.**
- For an open: the bridge holds every file in the admitted set — denying write, delete and rename — from
  inspection until GH2's open returns, and binds the containment check to those handles. Step 1a must show
  that GH2 can open a file held this way and that swapping a folder or junction along the path is caught.
- For a solve Rook starts: the admitted set is held the same way until the solve has settled, so the provider
  files GH2 opens during the solve are the bytes that were inspected. Step 1a must show this is possible.
- **There is no fallback that checks after the fact.** Revision 1 proposed re-hashing after GH2's open; that
  lets through the very call the owner decided to refuse, and cannot undo it.
- GH2 has an internal event raised when a provider is about to be loaded, with a cancel flag, but it is
  private and is raised after the provider file has been opened [STATIC, `astra-round5-check2.out.txt`]. Rook
  does not use it. It is worth the owner mentioning to McNeel.

**After the operation.** For a solve Rook started, the bridge compares the providers GH2 reports having
used with the admitted set. A difference is reported in the receipt as a failed guarantee, plainly. This
detects; it does not prevent.

**What admission does not cover — stated, never implied otherwise**
- **L-1.** The execution routes (G-2a).
- **L-2.** Solves Rook did not start: the user moving a slider, GH2 re-solving when a provider changes.
- **L-3.** Paths that arrive as input data (class 3 of F-6), and anything a script or third-party component
  does. Under a trusted root these are trusted by location (TR-5).
- **L-4.** A file that appears, during a solve, at a stored location that was empty when admitted. It is
  inside a trusted root by item 3; its own providers were not inspected. The after-check reports it.
- **L-5.** Operations other than open and solve — save, backup, animation, bake. Designed in 4a.

**The receipt** says which of these applied: the three keys; the admitted set with content keys; what was
unexamined; what was missing; whether the inputs were held; the after-check's result. Rook's messages are
built from the receipt and do not say "safe".

**Stop conditions** — each ends in a refusal or a decision by the owner, never in a weaker check:
- **SC-1.** GH2 cannot open a held file. Then a second way of handing GH2 stable input is tried: GH2's public
  constructor that builds a document from a reader, over the bytes already inspected [STATIC: it exists;
  whether it behaves as an open does is unknown]. If neither works, Rook's GH2 open is **not built** and the
  design returns to the owner.
- **SC-2.** Holding through a solve is not possible. Then receipts say "inputs not held during the solve",
  and the owner decides before 4a ships whether that is acceptable.
- **SC-3.** Step 1a or a later build shows a way of bringing in a definition or declaring a location that is
  not in the examined-types table. It joins the table before 4a ships, or 4a waits.
- **SC-4.** A measurement 1a was to make could not be made. The capability it would have justified is left
  out, and listed.

### 5.7 The project index (Python, no Rhino)

- **PI-1.** A project is a folder Rook is asked to index. Its id and root are kept in a small registry that is
  **not** part of the rebuildable index, so the id survives a rebuild [CALL]. The index itself is SQLite
  under `%LOCALAPPDATA%\Rook\gh2\projects\<project id>\`; Rook writes nothing into the user's folder.
- **PI-2.** The index holds **scans**. A scan has an id, a time, the machine it ran on, and the files it saw
  with their content keys. It is a view of a folder at a moment. It is not a pinned set of revisions and does
  not claim to be one (October's `RevisionSet` is a later step, with GraphRoots).
- **PI-3.** Three kinds of link, never mixed:
  - *Declared* — what a file's bytes say (R2's inspection): stored paths, slots, names. Inactive slots and the
    unused path form are declared candidates, not reads.
  - *Predicted* — what Rook expects GH2 to use, by the resolution rule step 1a measures, for this scan.
  - *Observed* — what GH2 was seen to use after a solve Rook started (from 5.6's after-check).
- **PI-4.** Questions it answers, each within the scanned folder: which files here read from this file; what
  this file declares it reads and from where; what names a file publishes; where a published name is
  predicted to be used; which predicted links change if this file is renamed or moved; which declared targets
  are missing, outside the project, or outside every trusted root; which files are the same bytes; which
  clusters share an inner document.
- **PI-5.** Every answer carries its scope and age: "in this project, as scanned at 14:02 on this machine".
  It says what it cannot know — consumers outside the scanned folder, and whether files have changed since,
  which it reports as **unknown** unless it has just re-checked, additions and deletions included. "A plug-in
  is missing" is said only against a named Rhino's dated inventory. A refused file is listed as refused with
  the cause, never left out.
- **PI-6.** The index is reached from Python directly; Rook's agents and the MCP tools both import it. It has
  no native route because it needs no Rhino — a deliberate exception to "HTTP first".
- **PI-7.** How GH2 matches a `Listen` name to `Shout` names is taken from step 1a, not assumed.
- **PI-8.** Step 4b's own check keeps revision 3's: answers compared with GH2 opened by hand on a real folder.

### 5.8 Knowledge — only what is fixed here

Three sources, three lifetimes, kept apart in storage and joined when queried:

| | What | Lifetime | Where |
|---|---|---|---|
| **K1** | What GH2 gives: component types, ports, help | Per GH2 build | Generated on the user's machine from their own Rhino 9. Never in Rook's repository or installer |
| **K2** | What a folder is: files, declared facts, links | Rebuildable | The project index. Private to the user |
| **K3** | What was learned | Durable | Its own store; designed with the knowledge step |

Fixed here: K3 is **not** bound to a path, a project-relative path, or a content key. A note bound to a path
follows whatever file is put there and is lost on a rename; a note bound to bytes is lost on the first edit.
How it is bound is the knowledge step's design, under the identity rules of 5.5. The owner's first thought
that the project graph "should be what the knowledge graph becomes" is taken up there too.

### 5.9 GraphRoots

**What exists in their model** [STATIC, pinned checkout `8ec1bb3`]: documents, nodes, ports, wires, groups,
nested documents, component types tied to plug-in versions, tool-specific data in namespaced keys holding
single values or flat lists, a version per file made from its bytes, and one root document per import.

**What a GH2 import runs into against that checkout** — each is a change for them to agree, not for Rook to
work around:

| Issue | Evidence |
|---|---|
| Their import accepts only the origins `grasshopper` and `dynamo`. A GH2 origin is rejected | `ImportSnapshotValidator.cs`, `RequireImportOrigin` |
| A GH2 file has no stable document id to give them | 5.5 |
| Two byte-identical files in different places get the same version id. Nodes and ports are keyed by version id and their own id, without the document id — so two documents would share children | `graph-model.md`, equality table |
| A cluster instance and its boundary ports need more than "this document nests that one" | Their own open issue 1 [PUBLIC] |
| A link between files is a stored path, not a version; the same bytes can point at different providers over time | 5.6 |
| A new importer that maps the same bytes differently must not overwrite an earlier import | `CONTRACTS.md`, foundation binding rules |

**What Rook does meanwhile.** Declared facts stay in Rook's inspection results; predicted and observed links
stay in Rook's index and refer to GraphRoots' keys. Nothing is written into a GraphRoots store under labels
or origins they have not agreed (the October rule).

**The contribution — step 4c.** A **prototype** in a fork of their repository: R1, a builder from an
inspection result with `structure` to their import form, and the smallest changes to their validator that a
GH2 import needs, each written up as a proposal in the form of their open ones. It counts as working when an
import **and a read-back** pass, including for two identical files in different folders and for shared
clusters, with the guard against a conflicting re-import in place. Declared file slots go in namespaced keys
as flat lists. Whether it is offered, when, with Rook's reader or a wrapper, and under their licence, are the
owner's decisions at that step. A written proposal for links between files and for a pinned set of files
follows once real multi-file projects exist to test it.

### 5.10 Provenance and licence

- **PL-1. What has happened.** During research on 2026-11-21 and 22 the layout of the container was read from
  McNeel's compiled reading library, and a research parser was written from that; its own header says so.
- **PL-2. What will be done.** The format description is written by observing files: a rule enters it when a
  witness file shows it (F-5), and not otherwise. Witnesses are of two classes — files written through GH2's
  public interface, and files McNeel ships — and each rule says which.
- **PL-3. The working rule** — decided by the owner on 2026-11-22 ("Q1: As written."):
  - Whoever writes the description has already seen the layout; this is stated, and the earlier knowledge is
    used only as a guess to test. The research material (`artifacts\rhino9-gh2\research\`, the research
    parser, the API graph) is not opened while writing it.
  - The readers are written by sessions given the description, the fixtures and the examined-types table, and
    not the research material or the API graph.
  - So that this can be checked afterwards: the description carries a table of rule → witness → the variation
    that shows it; the bundle handed to each reader-writing session is frozen and recorded with a hash.
- **PL-4. What ships and what does not.** McNeel's library, the API graph and the research parser never ship.
  McNeel's library is used on developer machines as the oracle, on known-good fixtures only.
- **PL-5. McNeel's licence** for Rhino 9 (`https://www.rhino3d.com/9/eula/`, page dated 15 June 2026 [PUBLIC])
  forbids reverse engineering, decompiling or disassembling the software, except where the law specifically
  requires that to be allowed, and forbids distributing any part of the software or what accompanies it. It
  does not mention plug-ins, the SDK or file formats. This design does not claim to know how that applies to
  the research already done or to what is planned. Nobody qualified has looked at it.
- **PL-6. Before anything is published** — the fixtures, the format description, the examined-types table, a
  contribution — the owner decides, under the still-open licence question of revision 3 (B3). One thing to
  look at then: a saved GH2 file contains McNeel's own text, such as component descriptions
  [STATIC, `peek.script-provider.out.txt`], so fixtures are not free of it.
- **PL-7.** Revision 3's R13 rebuilds and compares the API graph on each Rhino 9 update. That is a developer
  tool and depends on the same decision. Without it, upkeep rests on regenerating the fixtures, re-running the
  tests, and item 2 of admission: a McNeel type that is not in the table is refused until examined.

## 6. What the owner would see

Steps 1a and 3 have no screen. What changes for someone using Rook, later:

```
> open C:\Projects\Tower\facade\panels.ghz

Refused before opening.
  panels.ghz reads "GridSpacing" from ..\shared\grid.ghz              under a trusted folder
  grid.ghz   reads "SiteOrigin"  from D:\Downloads\site-setup.ghz     NOT under a trusted folder
Nothing was opened. To allow it, move site-setup.ghz into C:\Projects\Tower, or trust D:\Downloads.
```

```
> open C:\Projects\Tower\structure\frames.ghz

Opened. Checked before opening: this file and 2 files it reads from, all under C:\Projects\Tower.
Not visible to this check: 1 script component; 3 components from the plug-in "Kangaroo".
```

```
> who reads from shared\grid.ghz?      (this project, scanned 14:02 on this machine; changes since: not checked)

  facade\panels.ghz     declares reads of GridSpacing, GridOrigin
  structure\frames.ghz  declares a read of GridSpacing
  Files outside this project are not seen.
```

## 7. Steps and order

| Step | What | Ends with | Needs |
|---|---|---|---|
| **1a** | Format probes and fixtures, in Rhino 9 | Section 7.1 | Rhino 9 |
| **1b** | Bridge probes, in Rhino 9 | All the remaining probes of revision 3's S0, as listed there. Planned with 4a. Some need the owner present, McNeel's AI panel, or a third-party GH2 plug-in installed | Rhino 9; before 4a |
| **2** | Rook installs on Rhino 9 | Revision 3's S1, unchanged. Can ship alone | — |
| **3** | Format description, examined-types table, R1, R2 | 5.4's acceptance table | 1a's report |
| **3s** | `structure` in R2 | Ports, wires and groups for all positive files, checked against GH2 | 3 |
| **4a** | The bridge | Skeleton; the keys; admission (5.6); then read, write and documents — revision 3's S2–S5 without the reader. Its read step keeps revision 3's check: snapshots of the shipped examples agree with the archive reader on objects, ids, and wire counts **and endpoints** | 3, 1b; its read step needs 3s |
| **4b** | The project index | 5.7 | 3; its link questions need 3s |
| **4c** | GraphRoots prototype | 5.9 | 3s, and `structure` in R1 |
| **5** | Runs across a collection | Revision 3's S8, under B1's unattended-run rules | 4a, 4b |

- 1a, 1b and 2 are independent. 4a, 4b and 4c run side by side.
- Later and unchanged from revision 3: knowledge (S6), scripts and Chirp (S9), migration (S10), McNeel's
  panel (S11).
- **The first plan covers step 1a only.** Step 3's rules — what can be held, how paths resolve, how shared
  documents are found, what the examined-types table contains, which forms are unsupported — are 1a's
  results. Step 3 is planned from 1a's report; it needs a new approval only if a stop condition was hit.

### 7.1 Step 1a in detail

Everything here runs in Rhino 9 on a developer machine, on files the campaign writes itself or that McNeel
ships. Each probe saves its output with the build, the process and the hash of its script (B4), and names the
wrong explanation it rules out.

- **P-0. A known starting state.** The list of plug-ins GH2 has loaded is recorded before and after the
  probes' library load, with whether any is not McNeel's. If the profile has third-party GH2 plug-ins, that is
  stated in every result; qualifying what a library load brings in remains 1b's.
- **P-1. Fixtures** (5.3): the generator, the generated files with both records, the six hand-saved files, the
  survey of the shipped examples (format versions, entry names, manifest forms).
- **P-2. The container, by variation:** for each value type and each structural rule, two files differing in
  that one thing.
- **P-3. How paths resolve:** both forms present and pointing at different existing files; only one existing;
  neither; the consumer moved; the provider moved; a file appearing at the empty location while the consumer
  is open; the same inside a cluster, to find which folder a relative path there is resolved against.
- **P-4. Chains and their limits:** a chain of three; a cycle; a provider that fails; a provider with a
  missing plug-in; whether the whole provider solves or only what feeds the `Shout`.
- **P-5. When providers are read:** at the consumer's open, at its solve, or both; whether a second solve
  re-reads; observed at the moment the provider file is opened, not inferred from a result.
- **P-6. Holding:** whether GH2 opens a file held against write, delete and rename; whether it solves with
  the providers held; a folder or junction swapped along the path between check and open.
- **P-7. The other way in:** whether a document built by GH2's constructor from a reader over given bytes
  behaves as an opened one — registration, path, undo, dependencies.
- **P-8. Declared locations:** each row of the F-6 inventory confirmed with a fixture — where the location is
  stored, in what form, and what GH2 does with it on solve. Whether the image sampler accepts a web address.
- **P-9. Manifests:** each form, both, neither, and a manifest that disagrees with the objects in the file;
  what GH2 does on opening each.
- **P-10. Names:** how a `Listen` name is matched to `Shout` names.
- **P-11. Shared inner documents:** how a reference is resolved, and within what scope.
- **P-12. The oracle:** McNeel's library and GH2's live view, on the fixtures, in a form the step-3 tests can
  compare with.
- **P-13. Editor against interface:** how the hand-saved files differ from interface-saved ones.

1a ends with a report: for each probe the measured answer or "could not be measured" (SC-4); the three
classes of test file; the first examined-types table; any stop condition met.

## 8. Decided, called, open

**Decided by the owner** (words in the discussion draft, section 2, and here): build on Rook `main`; separate
GH2 bridge; `gh2_*` tools; build for the modular direction; contribute to GraphRoots with working code,
balanced with Rook's interest; Rook's own reader; A4 and the split order as the basis. On 2026-11-22:
- "Q1: As written." — the working rule (PL-3).
- "Q2: Yes — give me the 5–6 file checklist in Step 1a" — hand-saved files (appendix).
- "Q3: Refuse." — a failed check refuses.
- "Yes, Astra first" — Astra's review before approval.

**Claude's calls in this revision** — each can be changed before the plan:
- **C-1.** G-2 is stated with its limit, G-2a, instead of "every caller". Rook's execution routes are not
  changed by this design.
- **C-2.** Admission is separate from inspection, is made before every solve-capable operation, and inspects
  the live document for anything already open.
- **C-3.** No check after the fact. If stable input cannot be given to GH2, Rook's GH2 open is not built (SC-1).
- **C-4.** A McNeel type that is not in the examined-types table is refused; a script or third-party
  component is admitted under the location rule and named in the receipt.
- **C-5.** A missing provider does not refuse an open; it is reported. (Astra advised refusing.)
- **C-6.** A stored web address is refused.
- **C-7.** All stored forms and slots are checked, active or not.
- **C-8.** Only the user changes trusted roots.
- **C-9.** The index holds scans, not pinned sets; its registry of project ids is kept apart from it.
- **C-10.** How learned notes are bound is not decided here; only that paths and bytes will not do.
- **C-11.** Step 4c is a prototype in a fork with proposed changes, not an importer against their current code.
- **C-12.** The first plan covers step 1a only.
- **C-13.** The canonical JSON form; examined types have closed field lists.

**Open with the owner**
- **O-1.** G-2a: accept the guarantee as stated, or ask for a capability profile without the execution routes
  to be part of 4a's design. Nothing in 1a depends on it.
- **O-2.** What body of definitions comes first, and whether the owner has real GH2 files today.
- **O-3.** The licence position (PL-5 to PL-7; revision 3, B3). Nothing in 1a is published.
- **O-4.** Whether Astra re-checks this revision before approval.

## 9. Changes to revision 3

- Section 7's order is replaced by section 7 here. S0 → 1a and 1b; S1 → 2; the reader leaves S2 → 3 and 3s;
  S2–S5 → 4a, keeping S3's check on wire endpoints; S7 → 4b, keeping its check against a real folder; S8 → 5.
  Step 4c is new.
- B1's "open-time checks" become admission (5.6), which also runs before solves and looks at live documents.
- R4's document identity is kept in full in the live key.
- R12 gains: a file that passes Rook's reader must not be one that exhausts GH2.
- R13 is made conditional on the licence decision, with PL-7's alternative.
- Ledger row C22b is to be corrected when this design is approved: the second stored form is the relative
  path; the slot and active-slot setting are numbers a text scan cannot see.

## 10. Left to the builder

File and folder names within Rook's conventions; the numeric limits, by the rule in 5.4; the inspection
result's field names and JSON Schema; the index's tables; the form of ids; the names and shapes of tools; how
the generator is structured; how tests find a Rhino 9 install; how each reader skips large values.

## 11. What this rests on, and what is not established

| Claim | Class | Where | What it does not show |
|---|---|---|---|
| Solving a consumer ran a script in its provider | LIVE, one test | ledger C22a | A whole-provider solve; chains; when the provider is read |
| The consumer's bytes hold the provider's paths, slot and active-slot setting | STATIC, one file decoded: slot A, a same-folder relative path | `dependency-bytes.out.txt` | Other slots; that this is every way a file is brought in |
| `Listen` has four file slots and an active-slot setting | STATIC | `design-claims-check.out.txt` | That all are written in every case |
| GH2 prefers an existing relative path, then an existing absolute | STATIC, documentation text | `astra-round5-check.out.txt` | Behaviour after a move, or inside a cluster |
| The declared-location inventory of F-6 | STATIC, a search for file calls | `astra-round5-check.out.txt`, `…check2.out.txt` | Completeness; third-party types |
| "Data From File" reaches GH1 interop, which loads the GH1 plug-in on first use | STATIC, reported by Astra, not re-checked | round-5 review, R5-06 | That a `.ghdata` file can run a definition |
| GH2's open reads the whole archive without a filter | STATIC | `astra-round5-check.out.txt` | — |
| Provider files are opened by GH2's ordinary open, then solved | STATIC, call order in one method | same | When this runs relative to the consumer's solve |
| The provider-loading event is private | STATIC | `astra-round5-check2.out.txt` | — |
| GH2 can also build a document from a reader | STATIC | `astra-round5-check.out.txt` | That it behaves as an open |
| `Document.Identity` is not written to disk | STATIC, documentation text | `design-claims-check.out.txt` | — |
| 17 value types | STATIC, an enumeration | same | That each occurs in a file |
| 231 shipped examples: 230 in format version 2, one in version 1; two with the older manifest; none with neither | STATIC, survey of the files | `astra-round5-check.out.txt`; ledger C30 | — |
| McNeel's library: no visible limits; standard .NET references only; reads a file in a plain .NET process | STATIC; ledger C18 | `grasshopperio-*.out.txt` | — |
| Rook's execution routes can reach GH2 directly | STATIC; and the campaign's probes did so | `gh2_probes.py` | — |
| GraphRoots: one root per import; two origins accepted; version from bytes; node keys | STATIC, pinned checkout | files named in 5.9 | Their current development branch |
| GraphRoots' open work | PUBLIC, 2026-11-22; Astra could not retrieve it | issues 1 and 5, pull requests 4 and 6 | — |
| McNeel's Rhino 9 licence text | PUBLIC | PL-5 | How it applies |

**Not established** — 1a exists for most of these, and the design refuses or stops until they are:
- Whether everything a GH2 file can bring in or declare is in the examined-types table, for a given build.
- Whether a file's manifest agrees with its objects, and what GH2 does when it does not.
- Whether GH2 opens and solves with its inputs held; whether a path can be swapped under it.
- Whether the constructor-from-reader route is a usable open.
- How paths resolve after a move and inside clusters; chains, cycles, failing or missing providers.
- How names match; how shared inner documents are found.
- Whether every form in F-3 can be produced; whether editor-saved files differ.
- Whether the research parser's report that it read all 231 examples holds for a reader written from witnesses.
- How identical copies and re-imports behave at GraphRoots' boundary.
- Whether a live inspection through GH2's interface sees everything the file inspection sees.

**Risks**
- **RK-1.** GH2 is still changing. A stored field both readers skip, or a changed rule with regenerated
  expectations, would pass. So: fixtures from earlier builds are kept and re-read; behaviour is compared
  across builds; examined types have closed field lists; an unknown McNeel type is refused.
- **RK-2.** Two implementations of the GH2-aware layer. Bounded by the acceptance table and the closed lists.
- **RK-3.** GraphRoots may want a different shape. Bounded by keeping declared facts, predicted links and
  their model apart.
- **RK-4.** Admission is as good as the examined-types table. SC-3 and item 2 of the rule are the answer.
- **RK-5.** The stop conditions are real: SC-1 would mean Rook cannot open GH2 files through its own routes
  under the owner's "refuse" decision. 1a is ordered to find that out first (P-6, P-7).
- **RK-6.** Refusals may be frequent on real projects — a new GH2 build, an unknown field. Each names its
  cause and next step; how often it happens is measured in 4a on the owner's files.

## 12. What changed from revision 1, by Astra's findings

| Finding | Answered in |
|---|---|
| Root cause: one result used as both fact and permission | 5.1; 5.4 against 5.6 |
| R5-01 execution routes go around the check | G-2a; TR-2; L-1; O-1 |
| R5-02 unsaved and hand-opened documents; edits that solve | 5.6 "When" and "What is inspected" |
| R5-03 a provider changes after the check | 5.6 "Holding", "After the operation", L-2, L-4, SC-2 |
| R5-04 the after-the-fact fallback; missing paths under a junction | Fallback removed, SC-1; TR-3 |
| R5-05 "Data To File" and others missing from the list | F-6, by effect; admission item 3 |
| R5-06 unexamined components; manifests; what "loaded" means | F-6; 5.4 layer 3; admission item 2 |
| R5-07 limits that do not cover what GH2 then reads | 5.4 layer 1; the operation budget; X-2 |
| R5-08 two readers choosing differently | 5.4 duplicates, strict text, file order, closed lists, required sections |
| R5-09 tests that can pass falsely | 5.4 acceptance table |
| R5-10 the GraphRoots export cannot be imported as described | 5.9 |
| R5-11 identity against the October contracts | 5.5; 5.7 PI-1, PI-2; 5.8 |
| R5-12 index answers wider than a scan | 5.7 PI-3 to PI-5 |
| R5-13 provenance stated too strongly; licence page | 5.10; G-6 |
| R5-14 stop conditions; lost checks; first plan | 5.6 stop conditions; 7; 7.1; 3s |
| R5-15 evidence corrections | 1; 4; 11 |

Where this revision does **not** follow Astra: C-5 (a missing provider does not refuse an open), with the
reason given at item 4 of the rule.

---

## Appendix — files for the owner to save by hand in GH2's editor (step 1a)

Why: Rook can write files through GH2's interface, but it cannot press the editor's buttons, and files a
person saves may carry things an interface save does not.

How: in Rhino 9, in GH2's editor, using the editor's own Save. About five minutes. Put everything in one new
folder — suggested: `C:\UDEV\Rook\artifacts\rhino9-gh2\fixtures-hand\` (git-ignored). The steps say what each
file should contain, because the editor's exact menu names have not been checked; if something cannot be done
as described, skip it and say so — that is a finding too.

| # | File | What it contains |
|---|---|---|
| H1 | `h1-plain.ghz` | A slider, one or two components and a panel, wired. Before saving: move things, rename one, undo and redo a few times, pan and zoom |
| H2 | `h2-provider.ghz` and `h2-consumer.ghz` | Provider: a slider wired into a `Shout` named `Spacing`. Consumer: a `Listen` named `Spacing`, pointed at `h2-provider.ghz` with the editor's own file chooser. Same folder |
| H3 | `sub\h3-consumer-up.ghz` | In a subfolder. A `Listen` with `..\h2-provider.ghz` chosen in its first file slot and any other `.ghz` in its second, with the second made the active one |
| H4 | `h4-clusters.ghz` | A cluster made from a few components; a copy of that cluster beside it; a cluster that contains a cluster. If the editor lets a `Listen` inside a cluster point at a file, do that in one of them |
| H5 | `h5-files.ghz` | A `Shout` with streaming switched on, writing to a text file in the same folder. A "Data To File" component with a target file in the same folder. A "Data From File" component pointed at a `.ghdata` file if one is at hand; otherwise left empty |
| H6 | `ordner äö\h6-ünïcödé 名前.ghz` | Folder and file names with accents and non-Latin characters. Inside: a component and a group renamed the same way, and a C# or Python script component with one line of code |

Also welcome: any real GH2 file the owner already has and is content to use in tests.

Afterwards, tell Claude: the folder, the Rhino version shown in About, and anything skipped.
