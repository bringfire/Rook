# Rook on Grasshopper 2 — foundation design

**Status (2026-11-22): design, awaiting the owner's approval.** Nothing here is built. No plan is written until
the owner approves this document. Written by Claude after a discussion with the owner (Aaron) and a second
agent. Read once by a fresh reviewer as a builder and once by the second agent; their points and the owner's
answers to three questions are folded in (section 8). Not yet reviewed by Astra.

**What this document covers.** The parts everything else in the GH2 campaign stands on: Rook's own reader of
GH2 files, the check Rook makes before it opens a file, the project index, how documents are identified, how
this lines up with GraphRoots, and the order of work. It gives a detailed design for steps 1 and 3 and fixes
the contracts that steps 4a, 4b and 4c must honour. Each later step gets its own short design before its plan.

**How it relates to the earlier documents.**
- `2026-11-21-rhino9-gh2-campaign-proposal.md` (revision 3, reviewed four times by Astra): its findings (G1–G12),
  requirements (R1–R13) and boundaries (B1–B4) **stay in force** except where section 9 says otherwise. Its
  slice **order** (section 7) is replaced by section 7 here.
- `2026-11-22-rhino9-gh2-project-graph-design-draft.md`: the record of the discussion. Superseded by this
  document for decisions; kept for the owner's words and the evidence table.
- `artifacts\rhino9-gh2\claims-ledger.md`: the evidence. A claim here cites a ledger row or a file in
  `artifacts\rhino9-gh2\research\archive-dependency-peek\`.

Evidence tags: **[LIVE]** observed in a running Rhino 9, output saved · **[STATIC]** read from files,
assemblies or documentation without running the thing · **[PUBLIC]** read from GraphRoots' public GitHub pages
on 2026-11-22 · **[CALL]** a choice Claude made in writing this; the owner can change it.

---

## 1. Intent

GH2 lets one definition read named values from another file, declares the plug-ins a file needs, runs without
its editor, and reports results in a structured way. The owner reads this as a shift toward a modular codebase
and wants Rook built to support and use it:

> "I wanted to see if you agree that the devs are shifting to a modular codebase architecture, and my desire
> is to build Rook so that it fully supports and leverages that."

Two facts make this a foundation question, not a feature:

- **Solving a file runs the code of the files it reads from** [LIVE, ledger C22a]. So "may this file be
  opened?" is a question about a set of files, and Rook has to know that set before GH2 touches any of them.
- **The link between files is written in the consuming file and can be read without GH2** [STATIC, ledger
  C22b; `dependency-bytes.out.txt`]. So Rook can know the set by reading, without running anything.

The owner also decided that Rook becomes a contributor to GraphRoots, and what kind:

> "Rook should become a contributor there. I know the devs that at the core of that project."
> "yes, a working contribution, that is what we want, and we want to balance a functional, shareable
> contribution with what is best for Rook."

## 2. Goals, non-goals, anti-goals

**Goals**
- **G-1.** Rook reads a GH2 file safely, without Rhino and without running anything, and says what the file
  publishes, what it reads and from where, what it nests, and which plug-ins it needs.
- **G-2.** Nothing reaches GH2's "open" through Rook unless the file and every file it reads from, followed
  to the end, pass a stated trust rule. This holds for every caller: MCP tools, Rook's agents, the chat panel.
- **G-3.** Rook can answer questions about a folder of definitions as a whole — above all "who reads from
  this file?", which GH2 itself answers only for documents it has loaded.
- **G-4.** A single file with no project works with no extra ceremony.
- **G-5.** The reader Rook runs on every open is the code offered to GraphRoots.
- **G-6.** Every format rule Rook relies on can be reproduced by anyone with Rhino 9 from files written
  through GH2's public interface.

**Non-goals (this design)**
- The read and write tools (`gh2_snapshot`, `gh2_edit`, …). Their requirements stay as in revision 3; they are
  designed in step 4a.
- The knowledge store for GH2. Only where learned knowledge attaches is fixed here (section 5.8).
- Reading Grasshopper 1 files, migration, scripts, Chirp, McNeel's AI panel.
- A project or workspace file format of Rook's own.
- Any change to the GH1 tools or to Rook on Rhino 8.

**Anti-goals — these would make it a failure even if it works**
- **X-1.** A check that some caller can go around.
- **X-2.** A reader that can be crashed or exhausted by a crafted file.
- **X-3.** A reader that guesses: an unknown form read as "no dependency" instead of refused.
- **X-4.** Two readers that silently disagree.
- **X-5.** A private graph schema that GraphRoots would have to be translated into later.
- **X-6.** Shipping McNeel's library, or text derived from McNeel's compiled code.
- **X-7.** Saying anything about provenance that is not true.

## 3. Constraints

- Build on Rook `main`; never touch the `rook2` repository. Rhino 8 with Rook 1.8.0 keeps working.
- D2 and D3 (owner, 2026-11-22): a separate typed GH2 bridge assembly loaded only in Rhino 9; a parallel
  `gh2_*` tool family.
- Rook's agents and chat panel call Rhino over local HTTP and do not pass through the MCP server
  (`CLAUDE.md`, "Agents Do NOT Use MCP"). A rule enforced only in the MCP server is therefore not enforced.
- No new dependency inside RookNative or the net48 companion. Rook's Python side stays standard-library only
  for the reader.
- No McNeel binary is copied or shipped. `artifacts\rhino9-gh2\` stays local and git-ignored.
- Evidence rule B4 of revision 3 applies: a proof includes an observation the code under test did not
  produce, and tests are shown able to fail.
- Nothing is posted, signed or sent to GraphRoots or McNeel except by the owner.

## 4. Approaches

| | A1. Wrap McNeel's library | A2. One Python reader | A3. GraphRoots as Rook's store | **A4. Own bounded reader in two languages (chosen)** |
|---|---|---|---|---|
| Reads files with | `GrasshopperIO.dll` from the user's Rhino 9 | Rook's parser | As A1 | Rook's parser, in C# and in Python, from one written format description |
| Safe on crafted files | No — see below | If built with limits | No | Yes, by construction |
| Enforced at the door | Only via a child process per open | No — lives in Python | No | Yes — the C# reader is inside the bridge |
| Works without Rhino | Needs Rhino 9 and a .NET runtime | Yes | Needs a .NET 10 service | Index: yes (Python). Check: runs where the open happens |
| Goes to GraphRoots | The same wrapper | A second reader, later | Reader and a storage backend | The C# reader Rook runs daily |
| Main cost | Process isolation, runtime shipping | Check can be bypassed; contribution is separate code | Depends on an unmerged upstream change | The GH2-aware part exists twice |

Why A1 fell: McNeel's library copies a whole archive entry into memory and takes item and node counts from the
file, with no size, count or depth limit visible in its read methods [STATIC,
`grasshopperio-read-bounds.out.txt`]. A2 fell on the constraint about HTTP callers. A3 stays possible later:
what A4 produces is what GraphRoots imports.

The owner chose A4 on 2026-11-22 ("with this I think we're on the same page and we can start the design
document"), after stating "We want our own, better reader, if needed". The second agent proposed the two-language
split; Claude added that the check must run in the bridge.

The cost of A4 is accepted on these grounds: the container format is small; one written description and one
set of fixture files are the source both readers are built from; and section 5.3 makes any disagreement
between them a failing test.

## 5. Design

### 5.1 The parts

| Part | Language | Runs | Purpose | Ships with Rook |
|---|---|---|---|---|
| **Format description** | prose | — | The rules of the `.ghz` container and of the GH2 objects Rook reads, each tied to a fixture | Yes (and offered upstream) |
| **Fixture generator** | Python, run inside Rhino 9 | Developer machine | Writes `.ghz` files through GH2's public interface, with a manifest of what it wrote | Script yes; needs Rhino 9 to run |
| **Fixtures** | `.ghz` + manifest | Tests | The observable ground for every rule | Yes |
| **R1. C# reader** | C#, net8.0, no dependencies | Inside the GH2 bridge | The open-time check; later the GraphRoots importer's reader | Yes |
| **R2. Python reader** | Python, standard library | Rook's Python runtime, no Rhino | The project index | Yes |
| **R3. Oracle** | McNeel's `GrasshopperIO`, driven inside Rhino 9 | Developer machine only | A third answer to compare R1 and R2 against | No |
| **Inspection result** | JSON, one schema | — | What a reader says about a file; the contract R1 and R2 share | Schema yes |
| **Trusted roots** | one JSON file | Read by R1's host and by Python | Which folders' definitions may be run | Created on the user's machine |
| **Project index** | SQLite, per project | Rook's Python runtime | Files, interfaces and links of a folder | Created on the user's machine |

### 5.2 The format description and the fixtures

- **F-1.** The fixture generator writes files only through GH2's public interface, from inside Rhino 9. Beside
  each file it writes a manifest entry: what was placed, with which values. The manifest is the expectation
  the readers are tested against; it comes from the generator, not from a reader.
- **F-2.** Coverage required before step 3 can close: all 17 value types of the container; a path item with
  absolute only, relative only, and both; a `Listen` with each of its four file slots, with the active-slot
  setting at each value, and with no file; a `Shout` plain and with file streaming set; a `Listen` and a
  `Shout` at a cluster boundary; a cluster, a cluster inside a cluster, and two clusters sharing one inner
  document; a `Listen` with a file dependency **inside** a cluster; the "Data From File" component with its
  sources set; both plug-in manifest forms and neither; a file with non-ASCII names and paths; an empty document.
  [STATIC for the existence of each of these in GH2: `design-claims-check.out.txt`.] If GH2's public interface
  cannot produce one of them, the description says so and the reader **refuses** that form.
- **F-2a.** Files as users have them. The same definitions are also saved with every content option GH2's save
  offers (undo history, views, thumbnails and the rest), since the shipped examples are reported to be stripped
  of these. A small set of files saved **by hand in GH2's editor** is added by the owner, who agreed on
  2026-11-22 ("Q2: Yes"); the checklist is in the appendix. Their expectations are taken from GH2 itself on
  reopening them inside Rhino 9. Keyboard automation is not used to make them. Whether the owner also has real
  GH2 files to test against is still open (O-2).
- **F-3.** Every rule in the format description names the file that shows it: a fixture, or a shipped example
  observed as a file [CALL: a shipped example's bytes are an observation of a file, not of McNeel's code]. A
  rule that no file can show is worded as what was observed and what the reader does about it — for example
  "this byte is 0 in every file seen; any other value is refused", or "format version 1 was not seen; refused".
  A form with no file behind it is treated by the readers as unknown (refused).
- **F-4.** The description states its provenance truthfully (section 5.10).
- **F-5.** The 231 examples McNeel ships are a second test corpus where Rhino 9 is installed. They are read in
  place and never copied into the repository; tests that need them are skipped, visibly, where they are absent.

### 5.3 The reader

Both readers implement the same three layers and produce the same inspection result.

**Layer 1 — archive.** A `.ghz` is a zip [STATIC, C22b]. The reader lists entries, reads only the entries it
understands (`version`, `Document.root`, `Requirements.root`, `Plugins.txt`), and checks the format version.
Limits are enforced on the bytes actually decompressed, never on the sizes the zip claims.
- The entry-count limit counts **every** entry in the zip, not only the four that are read. An archive with a
  hundred thousand junk entries is refused.
- GH2's library accepts node entries ending `.root` or `.data` [STATIC, `grasshopperio-refs.out.txt`]. Step 1a
  lists every entry name seen across the fixtures, the hand-saved files and the shipped examples, and the
  format description says what each holds. A `.root` or `.data` entry that is not on that list is a refusal:
  it could hold a document the reader has not looked at [CALL]. Entries of other kinds (images, text) are
  counted and not read.

**Layer 2 — node tree.** Entries ending `.root` hold a tree of named nodes; each node holds named, indexed
items of one of 17 value types, single or as an array [STATIC; value-type list in
`design-claims-check.out.txt`; layout to be re-established from fixtures per F-3]. The reader:
- keeps a depth counter and checks it **before** descending (a stack overflow cannot be caught in .NET);
- rejects negative counts and counts that exceed the bytes remaining;
- never allocates from a count before checking it against a limit;
- treats the "serialisable object" type as opaque: length and SHA-256 only, never deserialised;
- skips large arrays without holding them in memory, while still counting them as work;
- requires that every byte of a node entry is consumed;
- walks the whole tree generically. A node or item the reader has no use for — undo history, views, a
  component it does not extract — is read past and counted, **not refused**. What is refused is an unknown
  *container* form anywhere in the file, or an unknown form *inside an object the reader extracts* [CALL].
  Without this rule the readers could pass every test and refuse every real file.

**Layer 3 — GH2 objects.** From the node tree the reader extracts, for the document and for every nested
cluster document, in sections:
- `interface` (required of both readers in step 3): the plug-in requirements in either manifest form; every
  object's instance id and type id; every `Listen` (name, cluster-boundary role, active-slot setting, and each
  populated slot's absolute and relative path as stored); every `Shout` (name, cluster-boundary role, streaming
  settings); every cluster and which inner document it uses; every "Data From File" source.
- `structure` (required of R2 in step 4b and of R1 in step 4c): ports, wires, groups, names and positions —
  what a graph of the definition needs.

**Limits.** One table of constants, identical in both readers, covering: archive size; entry count; bytes
decompressed per entry and in total; node depth; total nodes; total items; string length; array length;
cluster nesting depth; total work. Exceeding one is a refusal that names the limit. Initial values are set in
step 3 from the largest values measured across the fixtures and the shipped examples, with a stated margin
[CALL: the numbers are the builder's; the list and the rule are fixed here].

**Refusals.** The result of reading is either a complete inspection result or a refusal with a code and a
plain cause. There is no partial result. Refused, not guessed: an unknown format version; an unknown value
type; the legacy shared-storage flag set; a truncated or over-long entry; a path item or a dependency slot in
a form the description does not cover; any limit exceeded.

**The inspection result** is a pure function of the file's bytes: the same bytes give the same result on any
machine, in either language. It therefore holds what the file *declares* and nothing that depends on where the
file sits. Which actual file a stored path points to is decided later, by the check (5.6) and the index (5.7).

- Canonical form: UTF-8 JSON, keys sorted, no insignificant whitespace. Floating-point and other
  non-integer values are written as the hexadecimal of their stored bytes, and large binary values as length
  plus SHA-256, so the two languages cannot differ in formatting [CALL].
- It carries: schema number; the file's SHA-256 and byte length; the format version; which sections it
  contains; then the sections.
- A reader states which sections it implements. Comparing two results compares the sections both have.

**Acceptance for the readers (step 3).** All of:
- **T-1.** R1 and R2 give byte-identical inspection results on every fixture, and on every shipped example
  where Rhino 9 is installed.
- **T-2.** The `interface` section equals the generator's manifest for every fixture.
- **T-3.** The node tree equals what McNeel's library reports for the same file, run inside Rhino 9 on a
  developer machine (R3). This is the independent observation rule B4 asks for.
- **T-4.** For each limit and each refusal there is a hand-built file that triggers exactly that refusal, in
  both readers, within a time and memory bound — including a zip that expands enormously, a deeply nested
  tree, and counts far larger than the file.
- **T-5.** Each of T-1 to T-4 is shown to fail when the rule it tests is broken in a copy of a reader.
- **T-6.** Real files are read, not refused: every fixture of F-2 and F-2a, and every shipped example in a
  format version the description covers. Step 3's report lists every file that was refused, with the cause;
  the list is expected to be empty, and a non-empty list is resolved or accepted by the owner before 4a starts.

### 5.4 Identity — three keys, never one

A GH2 file stores no identity of its own: `Document.Identity` is documented as assigned when the document is
created in memory and not written to disk [STATIC, `design-claims-check.out.txt`]. So three different things
must not be folded into one key:

| Key | What it identifies | Made of | Used by |
|---|---|---|---|
| **Live key** | A document open in one Rhino process right now, saved or not | Rook's existing identity for the Rhino process + GH2's run-time `Identity` | Bridge tools (4a) |
| **Locator** | Where a file is | The final real path. Inside a project also: project id + path relative to the project root, `/`-separated, compared case-insensitively on Windows, original case kept | The join between an open document and the index (4a ↔ 4b) |
| **Content key** | Exactly these bytes | SHA-256 of the file. Also GraphRoots' `VersionId`: UUID5 of the same bytes under GraphRoots' file namespace [STATIC, `LoaderContext.cs` in the pinned checkout] | Index (4b), the open receipt (4a), GraphRoots (4c) |

Every open receipt from the bridge carries all three. An unsaved document has a live key only.

Not fixed here, because it is GraphRoots' to agree (section 5.9): what GraphRoots' `DocumentId` is for a GH2
file, and the identity of a nested cluster document.

### 5.5 Trusted roots

- **TR-1.** One file holds the list of trusted folders: `%LOCALAPPDATA%\Rook\gh2\trusted-roots.json` [CALL].
  The bridge and Rook's Python side both read this file; neither keeps its own list.
- **TR-2.** Only the user adds or removes a root — in Rook's panel, or by editing the file. **No tool an agent
  can call writes this file** [CALL]. A read-only tool reports the roots and, for a refused path, the cause and
  the next step ("ask the user to trust this folder").
- **TR-3.** A path is under a root when its *final real path* — after resolving links and junctions — lies
  inside the root's final real path, compared segment by segment. A path that does not exist yet is compared
  after normalising it without resolution.
- **TR-4.** The containment rule has its own shared test cases (links, junctions, `..`, case, trailing
  separators, UNC paths, long paths, a root inside another root), run against both implementations.
- **TR-5.** What a trusted root means: definitions inside it may be run. It is trust **by location**. It does
  not confine what their scripts then read or write (revision 3, B1), and it covers whatever the folder holds
  later, not only what it held when checked.
- **TR-6.** A project (5.7) is not a trusted root. Indexing a folder only reads, so any folder may be
  indexed; opening a file in it still needs a trusted root.

### 5.6 The open-time check (in the bridge)

The bridge is the only code in Rook that calls GH2's "open". Before that call, in the same operation:

1. **Path and type.** Resolve the final real path. Anything but `.ghz` is refused with the cause (`.gh` and
   `.ghx` until migration is handled deliberately — revision 3, R10). The path must be under a trusted root.
2. **Read once.** Open the file for reading, denying writers, and read it through that handle with R1. Compute
   the content key from the same bytes.
3. **Follow every path the file declares.** In the document and in every nested cluster:
   - **`Listen` file slots** — every populated slot, active or not, in both stored forms: the absolute path,
     and the relative path resolved against the folder of the file that holds it. Each target must be under a
     trusted root. A target that exists and is a `.ghz` is read the same way and followed in turn; other file
     types are end points. A target that is a `.gh` or `.ghx` is refused.
   - **"Data From File" sources** — every populated source, active or not. Each must be under a trusted root.
     They are end points: a data file is read by GH2, not run. [STATIC: the component stores an active slot
     and three sources and reads `.ghdata` files; `design-claims-check.out.txt`.]
   - **`Shout` streaming path** — wherever one is stored, whether streaming is switched on or not [CALL]. It
     must be under a trusted root. With streaming on, a solve **writes** that file with no script involved
     [STATIC, same file].
   A set of visited final paths ends cycles; a limit on the number of files ends runaway chains. How the last
   two store their paths (as text, absolute or relative) is taken from step 1a's fixtures; a form the
   description does not cover is a refusal.
4. **Plug-ins.** A file that needs a plug-in that is not available is refused with the list, until step 4a's
   document work handles placeholders. "Available" means: in the set of plug-ins the bridge has loaded under
   its stated rule (revision 3, R2). The bridge finishes that load before the first check, because GH2
   registers no component types until its libraries are loaded [LIVE, revision 3 R2] — a check never runs
   against an empty table. A plug-in that is installed but outside the bridge's rule is reported as that,
   apart from one that is not installed.
5. **Hold, open, release.** Keep the read handles on the whole set until GH2's open returns, so nothing in the
   set can change between the check and the open. If step 1a shows GH2 cannot open a file held this way, the
   fallback is: re-hash the set after the open and, on any difference, close the document and report it.
   What this does and does not close: it closes the gap between Rook's check and **GH2's open**. It does not
   reach the solve. Provider files are read again when the document solves, after the handles are released
   (when exactly GH2 reads them is not measured — ledger C22). A provider changed in between is governed by
   TR-5: it is still inside a trusted folder, and trusting a folder means trusting whoever can write to it.
6. **Receipt.** Return the three keys of the opened document and the list of files in its set with their
   content keys.

Rules that follow:
- **OC-1.** Both stored forms and all slots are checked because which form GH2 prefers, and when it switches
  slot, is not yet established. Step 1 measures it; the check may then be narrowed, never widened by default.
- **OC-2.** "Refused before anything is opened" is shown at GH2's own boundary — no call into GH2's open, no
  new document in GH2's list — as revision 3 requires.
- **OC-3.** The check is not repeated at solve time, and holding the files (item 5) protects only up to GH2's
  open. Trust is by location (TR-5): a provider that changes after the check is still inside a trusted root.
- **OC-3a.** What the check cannot see. Components that read a 3dm, a text file, coordinates or map data take
  their path as ordinary input data, which may be typed in, computed, or wired from elsewhere. The reader does
  not interpret those, and a script can read or write anywhere. These are covered by TR-5 only: the check
  decides which **definitions** may run, and covers the paths a file **declares** in the three forms of item
  3. It is not a sandbox, and Rook's messages must not suggest it is.
- **OC-4.** An edit made through Rook that sets a `Listen`'s file applies the same rule to the new target
  (designed in 4a).
- **OC-5.** A document the user opened by hand was not checked by Rook. Before Rook first asks GH2 to solve
  it, Rook runs the same check on its file; an unsaved document has no file set and is allowed [CALL; to be
  confirmed in 4a].
- **OC-6.** How strict: **refuse**. Decided by the owner on 2026-11-22 ("Q3: Refuse.").

### 5.7 The project index (Python, no Rhino)

- **PI-1.** A project is a folder the user or an agent asks Rook to index. It gets a project id. The index is
  a SQLite file under `%LOCALAPPDATA%\Rook\gh2\projects\<project id>\` [CALL]. Rook writes nothing into the
  user's folder. The index can be deleted and rebuilt at any time; nothing in it is original.
- **PI-2.** It holds, from R2's inspection results: each file with its locator and content key; each document
  and nested cluster document; objects with type ids; the names each file publishes and reads; each declared
  file slot; the plug-ins each file needs; and — from step 4b's `structure` section — ports and wires.
- **PI-3.** On top of the declared facts it computes *resolved links* for the folder as it is now: which file
  each stored path points to, which published names match which reads, and what is missing, outside the
  project, outside every trusted root, unreadable, or cyclic. Resolved links are kept apart from declared
  facts and are recomputed when files change.
- **PI-4.** It must answer, at least: who reads from this file; what this file reads and from where; what
  names a file publishes; where a published name is used; what breaks if this file is renamed or moved; which
  links are broken; which files need a plug-in that is missing; which clusters are the same definition.
- **PI-5.** Every answer says when the index was built and whether the files it rests on have changed since.
  A file the reader refused appears as refused, with the cause — never omitted.
- **PI-6.** The index is reached by Python code directly — Rook's agents and the MCP tools both import it. It
  has no native HTTP route, because it needs no Rhino. This is a deliberate exception to "HTTP first"; the
  rule exists so that agents can reach what MCP can, and here they can.
- **PI-7.** How GH2 matches a `Listen` name to `Shout` names (plain, pattern, id) is taken from step 1's
  probes, not assumed.

### 5.8 Where knowledge attaches

One graph to query, three sources, three lifetimes — kept apart in storage:

| | What | Lifetime | Where |
|---|---|---|---|
| **K1** | What GH2 gives: component types, ports, help | Per GH2 build; regenerated | Generated on the user's machine from their own Rhino 9, under `%LOCALAPPDATA%\Rook\gh2\catalogue\<build>\`. Never in Rook's repository or installer |
| **K2** | What a project is: files, interfaces, links | Rebuildable from the files | The project index (5.7). Private to the user |
| **K3** | What was learned: corrections, gotchas, what a module is for | Durable; cannot be rebuilt | Its own store, designed with the knowledge step |

Fixed here: K3 notes attach to **real nodes** — a K1 type id, or a K2 logical identity (project id + relative
path, optionally an object's instance id or a published name) — not to a content key, so a note survives an
edit to the file. Everything else about K3, and the owner's first thought that the project graph "should be
what the knowledge graph becomes", is taken up in the knowledge step's design. The GH1 knowledge store stays
as it is for GH1.

### 5.9 GraphRoots

**What lines up today** [STATIC, pinned checkout `8ec1bb3`]: documents, nodes, ports, wires, groups, nested
documents for clusters, component types tied to plug-in versions, tool-specific data in namespaced keys, and a
content-addressed version of each file. The inspection result is designed so that each of its facts maps to
one of these.

**What does not, and what Rook does meanwhile**

| Gap | Why it is theirs to decide | Rook's interim |
|---|---|---|
| No stable `DocumentId` in a GH2 file | Their model assumes the source tool supplies one | The locator (5.4). In an export: project id + relative path, marked provisional |
| GH2 has its own component catalogue | Their `Origin` values are `grasshopper`, `dynamo`, `graphroots` | A separate origin for GH2, marked provisional |
| A link between separate files | Their import takes one root document and requires every relation to end inside it; a `Listen` stores a path, not a version, so the same bytes can point at different providers over time | *Declared* slots go in namespaced keys on the `Listen` node — they depend only on the file's bytes. *Resolved* links stay in Rook's index and reference GraphRoots' keys |
| A set of files pinned together | Nothing above a document exists in their model | Rook's index is that set, for one folder at one time |

The October research set the rule this follows: do not reinterpret GraphRoots' labels privately; keep Rook's
extra facts as Rook's records that reference GraphRoots' identities until an extension is agreed.

**The contribution, in order**
1. **Step 4c — a working GH2 importer.** R1 plus a builder that turns an inspection result (with `structure`)
   into GraphRoots' import form, in their repository's layout, with their tests, importing the fixtures. It
   brings the `DocumentId` and origin questions with running code. The owner decides when and how it is offered.
2. **Later — a written proposal** for declared references between files and for a pinned set of files, in the
   form their open relationship proposal takes [PUBLIC, issue 1], once real multi-file projects exist to test it.

Not assumed: that GraphRoots wants Rook's own reader over a wrapper of McNeel's library, as their GH1 importer
does. Step 4c can offer either; the builder that maps to their model is the same.

Offering Rook's reader upstream means licensing that code under their terms (Apache 2.0). That is the owner's
decision at step 4c; nothing before it depends on it.

### 5.10 Provenance and licence

- **PL-1.** What is true, and what the format description will say: the layout was first seen by reading
  McNeel's compiled reading library during research on 2026-11-21 and 22; every rule Rook relies on was then
  re-established from files written through GH2's public interface, and is reproducible from the fixtures.
- **PL-2.** Nothing taken from McNeel's compiled code ships: not the API graph, not the research parser, not
  text derived from either. R1 and R2 are written from the format description.
- **PL-2a. The working rule** — decided by the owner on 2026-11-22 ("Q1: As written."):
  - The **format description** is written by observing files. Whoever writes it has already seen the layout in
    the research material; that is disclosed (PL-1), and the earlier knowledge is used only as a guess to
    test — a rule enters the description when a file shows it, and not otherwise. The research material
    (`artifacts\rhino9-gh2\research\`, the scratch parser, the API graph) is not opened while writing it.
  - The **readers** are written by sessions that are given the format description and the fixtures and are
    **not** given the research material or the API graph. So the code is written from the description alone.
  - The alternative that was not chosen: a fully blind description, written by a session that has never seen
    the research material.
- **PL-3.** McNeel's library is used through its public interface, inside Rhino 9, on developer machines, as
  the oracle (T-3). It is not copied, shipped or referenced by anything that ships.
- **PL-4.** McNeel's licence forbids deriving the software's structure from its compiled form, except where
  the law requires that to be allowed, and forbids distributing any part of it (`https://www.rhino3d.com/eula/`,
  page dated 6 March 2026). PL-1 to PL-3 are how this design stays clear of both. This is not legal advice and
  nobody qualified has reviewed it.
- **PL-5.** Still the owner's open call (revision 3, B3): whether the API graph may stay as a standing tool.
  This design does not depend on the answer.

## 6. What the owner would see

Nothing in steps 1–3 has a screen. What changes for someone using Rook:

```
> open C:\Projects\Tower\facade\panels.ghz

Refused before opening.
  panels.ghz reads "GridSpacing" from ..\shared\grid.ghz              trusted
  grid.ghz   reads "SiteOrigin"  from D:\Downloads\site-setup.ghz     NOT under a trusted folder
Nothing was opened. To allow it, trust D:\Downloads (not recommended) or move site-setup.ghz
into C:\Projects\Tower.
```

```
> who reads from shared\grid.ghz?        (index built 14:02, no files changed since)

  facade\panels.ghz     reads GridSpacing, GridOrigin
  structure\frames.ghz  reads GridSpacing
  2 files, 3 reads. 1 broken link elsewhere: core\stairs.ghz reads "Levels" from shared\levels.ghz (missing).
```

## 7. Steps and order

| Step | What | Ends with | Needs |
|---|---|---|---|
| **1a** | Format probes and fixtures, in Rhino 9 | The fixture generator and fixtures (5.2); measured answers for: which stored path form GH2 uses and when; chains, cycles, a missing and a moved provider; a `Listen` inside a cluster; how names match; whether GH2 can open a file held against writers; whether editor-saved and interface-saved files differ; the oracle run | Rhino 9 |
| **1b** | Bridge probes, in Rhino 9 | **All** the remaining probes of revision 3's S0, as listed there (plug-in scope of a GH2 load on a profile with a third-party plug-in; thread affinity; events from user and RhinoAI edits; merged undo records; which solution a receipt belongs to; a real fault; bake update; scripted `GH2` options). Planned with 4a, not in the first plan. Some need the owner present, McNeel's AI panel set up, or a third-party GH2 plug-in installed; those are asked for when 1b is planned | Rhino 9; before 4a |
| **2** | Rook installs on Rhino 9 | Revision 3's S1, unchanged. Can ship alone | Nothing else |
| **3** | Format description, R1, R2, shared contract | T-1 to T-6 pass (5.3); trusted-roots rule with its shared cases (5.5) | Step 1a |
| **4a** | The bridge | Skeleton, the three keys, the open-time check (5.6), then read, write and documents — revision 3's S2–S5 without the reader | Steps 3 and 1b |
| **4b** | The project index | 5.7, with the `structure` section in R2 and the first project tools | Step 3 |
| **4c** | GraphRoots importer | 5.9, item 1 | Step 3, and `structure` in R1 |
| **5** | Runs across a collection | Revision 3's S8, under B1's unattended-run rules | 4a and 4b |

- Where this document says "step 1" without a letter, it means 1a.
- Steps 1a, 1b and 2 are independent of each other. 4a, 4b and 4c run side by side after step 3.
- Later and unchanged from revision 3: knowledge (S6), scripts and Chirp (S9), migration (S10), McNeel's
  panel (S11).
- The first plan covers **steps 1a and 3**. It needs no change to the Rhino 9 profile and, apart from the hand-saved files of the appendix, none
  of the owner's time. Step 2 already has its definition in revision 3. Steps 1b with 4a, 4b and 4c each get a
  short design, approved by the owner, before their plans.
- 4c is Claude's addition to the order the owner agreed (1, 2, 3, 4a alongside 4b, 5); it is where D6 and D7
  are carried out.

## 8. Decided, called, open

**Decided by the owner** (words and dates in the discussion draft, section 2): build on Rook `main`; separate
GH2 bridge; `gh2_*` tools; build for the modular direction; contribute to GraphRoots with working code,
balanced with Rook's interest; Rook's own reader; start this design on the basis of A4 and the split order.
On 2026-11-22, after the builder's review and a second agent's review of this document:
- "Q1: As written." — the working rule of PL-2a.
- "Q2: Yes — give me the 5–6 file checklist in Step 1a" — hand-saved files (F-2a, appendix).
- "Q3: Refuse." — a failed check refuses the open (OC-6).
- Four points to tighten, all folded in: "Data From File" and `Shout` streaming in the check (5.6, item 3);
  what holding the files does and does not close (5.6, item 5; OC-3); the entry-count limit and other node
  entries (5.3, layer 1); plug-ins checked against the loaded set (5.6, item 4).

**Claude's calls in this document** — each can be changed before the plan:
- **C-1.** (Now decided by the owner: refuse.)
- **C-2.** Only the user changes trusted roots; no agent-callable tool writes them (TR-2).
- **C-3.** Both stored path forms and all four slots are checked until step 1 shows which GH2 uses (OC-1).
- **C-4.** A dependency on a GH1 file is refused for now (5.6, item 3).
- **C-5.** A missing plug-in is a refusal until placeholders are handled in 4a (5.6, item 4).
- **C-6.** The index and trusted roots live under `%LOCALAPPDATA%\Rook\gh2\`; nothing is written into the
  user's folders (TR-1, PI-1).
- **C-7.** The index is reached from Python directly, with no native route (PI-6).
- **C-8.** K3 notes attach to logical identities, not content keys (5.8).
- **C-9.** Step 4c exists, and offers either Rook's reader or a wrapper (5.9).
- **C-10.** The canonical JSON form (5.3).
- **C-11.** Parts of a file the reader has no use for are read past, not refused (5.3, layer 2), and real
  files being read is an acceptance test (T-6). Added after the builder's review.
- **C-12.** Step 1 is split: 1a (format) is in the first plan, 1b (bridge probes, the full S0 list) goes with
  4a. Added after the builder's review.
- **C-13.** A shipped example's bytes count as an observed file for the format description (F-3).
- **C-14.** A `Shout` streaming path is checked wherever one is stored, even with streaming switched off, and
  every "Data From File" source is checked, active or not (5.6, item 3). Stricter than the reviewer asked;
  it follows C-3 and can be narrowed after step 1a.
- **C-15.** A `.root` or `.data` entry the format description does not list is a refusal (5.3, layer 1).
- **C-16.** The check's limits are stated, not hidden: paths that arrive as input data, and anything a script
  does, are outside it (OC-3a).

**Open with the owner**
- **O-2.** What body of definitions comes first — whose, GH1 today or new in GH2, how the files relate — and
  whether the owner has real GH2 files today. It decides whether 4a or 4b gets attention first, and adds to
  the test files; it does not change the shape.
- **O-3.** The licence position on the API graph (PL-5).
- **O-4.** Whether Astra reviews this document before the plan is written.

## 9. Changes to revision 3

- Section 7's order is replaced by section 7 here. S0 → step 1; S1 → step 2; the reader leaves S2 and becomes
  step 3; S2–S5 → step 4a; S7 → step 4b, moved ahead of S6; S8 → step 5. Step 4c is new.
- B1's reader is now two readers from one description, with the check in the bridge.
- B3 gains the posture of 5.10.
- O1 (index) and O2 (who depends on this file) move from "opportunities" to planned work.
- Ledger row C22b is corrected by `dependency-bytes.out.txt`: the second stored form is the relative path
  (folder `.`), and the slot index and active-slot setting are stored as numbers that a text scan cannot see.
  The ledger row itself is to be updated when this design is approved.

## 10. Left to the builder

File and folder names within Rook's conventions; the numeric limits (by the rule in 5.3); the inspection
result's exact field names and its JSON Schema; the index's table layout; the project id's form; the names
and shapes of the project tools; how the fixture generator is structured; how tests find a Rhino 9 install;
how the reader skips large values efficiently in each language.

## 11. What this rests on, and what is not established

| Claim | Class | Where |
|---|---|---|
| Solving a consumer runs the provider's scripts | LIVE, one test | ledger C22a |
| A `.ghz` is a zip; the `Listen`'s paths, slot index and active-slot setting are in `Document.root` | STATIC, bytes decoded for one file | `dependency-bytes.out.txt`, ledger C22b |
| `Listen` has four file slots and an active-slot setting (−1 none, 0–3) | STATIC | `design-claims-check.out.txt` |
| `Listen` is the only GH2 type that stores a path item; "Data From File" and `Shout` streaming store file paths another way | STATIC; an absence in the graph is a lead, not proof | same |
| A cluster stores an inner document or a reference to one by hash | STATIC | same |
| GH2's public open takes a path, not bytes | STATIC | same |
| `Document.Identity` is not written to disk | STATIC, documentation text | same |
| The container has 17 value types | STATIC | same |
| McNeel's library reads without visible limits; it references only standard .NET libraries | STATIC | `grasshopperio-read-bounds.out.txt`, `grasshopperio-refs.out.txt` |
| GraphRoots' model, single-root import, file-content version id | STATIC, pinned checkout | `graph-model.md`, `ImportSnapshotValidator.cs`, `LoaderContext.cs` |
| GraphRoots' open work | PUBLIC, 2026-11-22 | issues 1 and 5, pull requests 4 and 6 |

**Not established** — step 1 exists to settle these, and the design is conservative until it does:
- Which stored path form GH2 uses, and what happens when the provider has moved.
- Chains and cycles of files; a failing or missing provider; whether the whole provider solves.
- Whether a `Listen` inside a cluster can read from a file in practice, as the format allows.
- How names are matched between `Listen` and `Shout`.
- Whether GH2 opens a file that is held against writers.
- Whether every form in F-2 can be produced through GH2's public interface.
- Whether the research parser's report that it read all 231 shipped examples holds for a reader written from
  the fixtures (it comes from a sub-agent's work and was not re-run for this document).
- Whether files saved by GH2's editor differ from files saved through its interface.

**Also not established, added with the second review:** how "Data From File" and `Shout` streaming store
their paths; whether "Data From File" loads Grasshopper 1 to read its file (reported by the second agent, not
checked); whether any GH2 file keeps a document in an entry other than `Document.root`.

**Risks**
- **RK-1.** GH2 is still changing. The fixtures are regenerated and T-1 to T-3 re-run on each Rhino 9 update
  (revision 3, R13); a change in how an object is stored then shows as a failing test, in both readers.
- **RK-2.** Two implementations of the GH2-aware layer. Bounded by T-1 and by keeping layer 3 small.
- **RK-3.** GraphRoots may want a different shape. Bounded by keeping declared facts apart from resolved
  links, and Rook's records apart from their model.
- **RK-4.** The check is only as good as the list of ways a GH2 file can pull in another definition or declare
  a file it will read or write. Today that list is: `Listen` file slots (the only one that brings in another
  definition), "Data From File" sources, and the `Shout` streaming path. It comes from a search of the API
  graph, and an absence there is a lead, not proof. If step 1a or a later build shows another, it joins the
  check before 4a ships.

---

## Appendix — files for the owner to save by hand in GH2's editor (step 1a)

Why: Rook can write files through GH2's interface, but it cannot press the editor's buttons, and files a
person saves may carry things an interface save does not. These files are the check on that.

How: in Rhino 9, in GH2's editor, using the editor's own Save. About five minutes. Put everything in one new
folder — suggested: `C:\UDEV\Rook\artifacts\rhino9-gh2\fixtures-hand\` (git-ignored). The steps are described
by what the file should contain, because the editor's exact menu names have not been checked; if something
cannot be done as described, skip it and say so — that is a finding too.

| # | File | What it contains |
|---|---|---|
| H1 | `h1-plain.ghz` | A slider, one or two components and a panel, wired. Before saving: move things, rename one, undo and redo a few times, pan and zoom |
| H2 | `h2-provider.ghz` and `h2-consumer.ghz` | Provider: a slider wired into a `Shout` named `Spacing`. Consumer: a `Listen` named `Spacing`, pointed at `h2-provider.ghz` with the editor's own file chooser. Same folder |
| H3 | `sub\h3-consumer-up.ghz` | In a subfolder. A `Listen` with `..\h2-provider.ghz` chosen in its first file slot and any other `.ghz` in its second, with the second made the active one |
| H4 | `h4-clusters.ghz` | A cluster made from a few components; a copy of that cluster beside it; a cluster that contains a cluster. If the editor lets a `Listen` inside a cluster point at a file, do that in one of them |
| H5 | `h5-files.ghz` | A `Shout` with streaming switched on, writing to a text file in the same folder. A "Data From File" component pointed at a `.ghdata` file if one is at hand; otherwise left empty |
| H6 | `ordner äö\h6-ünïcödé 名前.ghz` | Folder and file names with accents and non-Latin characters. Inside: a component and a group renamed the same way, and a C# or Python script component with one line of code |

Also welcome: any real GH2 file the owner already has and is content to use in tests.

Afterwards, tell Claude: the folder, the Rhino version shown in About, and anything skipped.
