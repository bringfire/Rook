# Rook on Grasshopper 2: the project graph — working draft

**Superseded for decisions (later on 2026-11-22) by `2026-11-22-rhino9-gh2-foundation-design.md`, which is the
design awaiting the owner's approval.** This file is kept as the record of the discussion: the owner's words,
what was raised but not decided, and the evidence table. One correction to it: E3 calls the second stored
path "the file name again"; it is the relative path (`dependency-bytes.out.txt`).

**Status when written (2026-11-22): working draft. Not a design, not approved, no approach chosen.** This file writes down a
discussion between the owner (Aaron) and Claude so that another agent can join it. Nothing here is built. The
approval gate still applies: the owner approves a design document before any plan is written. It was written in
one pass on 2026-11-22 from the conversation, by Claude, and the owner has not read or confirmed it.

How to read it: section 2 is what the owner decided, in the owner's words. Section 3 is what has evidence, with
the kind of evidence and where it is. Sections 4–6 are Claude's proposals and are **not** decided. Section 7 is
what is open. Do not state more than a section says.

## 1. Read first

| What | Where |
|---|---|
| Every campaign claim, its evidence and its limits (revision 3 plus row C22b) | `artifacts\rhino9-gh2\claims-ledger.md` |
| Campaign proposal, revision 3 — decisions D1–D3, boundaries B1–B4, slices S0–S11. Its slice order is canvas-first and **predates this discussion** | `docs\superpowers\specs\2026-11-21-rhino9-gh2-campaign-proposal.md` |
| GH2 concept map and folder index | `artifacts\rhino9-gh2\README.md` |
| GH2 API graph (revision 2), query tool, limits | `artifacts\rhino9-gh2\api-graph\` |
| Live probes and their outputs | `artifacts\rhino9-gh2\probes\` |
| GraphRoots checkout, pinned at `8ec1bb3` — do not update in place | `D:\RookPipelineQualification\research\2026-10-25-adoption-extension\sources\GraphRootsApi` |
| October research on adopting GraphRoots and Speckle | `D:\RookPipelineQualification\research\2026-10-25-adoption-extension\ADOPTION-MAP.md`, `CONTRACTS.md` |
| Hand-over note for sessions in this group | `%APPDATA%\Claude\side-session-notes\local_64c6ed25-d3d4-4177-a763-b31bb6940b99\rhino9-gh2-campaign-start.md` |

Standing rules for anyone working on this: nothing is committed and nothing is merged without the owner's
explicit approval; never touch the `rook2` repository; Rhino 8 with Rook 1.8.0 must keep working; use Rook's
MCP tools, never raw HTTP or keyboard automation; Codex ("Astra") is a read-only reviewer; nothing is posted,
signed or sent to GraphRoots or anyone else except by the owner.

## 2. Decided by the owner

| # | Decision | The owner's words | Date |
|---|---|---|---|
| D1 | Build on Rook `main`; leave the `rook2` repository alone | "we would like to get Rook working in Rhino 9 and leave rook2 alone for now." | 2026-11-22 |
| D2 | A separate typed GH2 bridge assembly, loaded only in Rhino 9 | "we are approved for D2, that seems like a requirement" | 2026-11-22 |
| D3 | A parallel `gh2_*` tool family | "D3 also seems like a requirement as well." | 2026-11-22 |
| D4 | Rook is built to support GH2's shift to a modular codebase | "I wanted to see if you agree that the devs are shifting to a modular codebase architecture, and my desire is to build Rook so that it fully supports and leverages that." | 2026-11-22 |
| D6 | Rook becomes a contributor to GraphRoots | "Rook should become a contributor there. I know the devs that at the core of that project." | 2026-11-22 |
| D7 | The contribution is working code, balanced against Rook's interest | "yes, a working contribution, that is what we want, and we want to balance a functional, shareable contribution with what is best for Rook." | 2026-11-22 |

There is no D5; the item that stood there was a first thought, not a decision, and is S2 below.

**Said by the owner, under discussion — not decisions:**

| # | Topic | The owner's words |
|---|---|---|
| S1 | The project graph as the spine of the campaign | "This is what I want to discuss further: 'The project graph may belong at the spine.'" Then: "I want to understand this 'project graph' idea...what is the graph, where is it, is it native to GH2?" |
| S2 | The knowledge graph becoming the project graph | "we have the knowledge graph still...although it is not that useful right now"; "it should be what the knowledge graph becomes is my first thought. What do you think?" |
| S3 | GraphRoots as the place to look | "check the D: drive for the graphroots repo." (D6 followed from this.) |
| S4 | Rook's own reader of GH2 files, after a second agent proposed one | "We want our own, better reader, if needed...we're not copying McNeel's code? What is the issue?" — a stated preference, conditional on need; the licence question (Q5) was still being discussed when this was said |

The owner has **not** said: that the project graph is the spine; that the slice order of revision 3 should
change; which approach in section 6 to take; anything about K1–K3 in section 5.

A note to the GraphRoots maintainers before the design was proposed by Claude and dropped after the owner
questioned it; the contribution happens when there is something working to show.

## 3. What has evidence

Evidence classes: LIVE = observed in a running Rhino 9 with saved output; STATIC = read from files, assemblies
or documentation without running the thing; PUBLIC = read from GraphRoots' public GitHub pages on 2026-11-22.

### 3.1 Grasshopper 2 files that read from other files

| # | Fact | Class | Evidence | Not covered |
|---|---|---|---|---|
| E1 | A `Listen` in one file takes its value from a `Shout` of the same name in another file; the value comes from the provider file, not from the consumer | LIVE | ledger C22; probes `P11_shout_listen_files`, `P11b_dependency_cold_reopen` | When the provider is read; caching |
| E2 | Solving the consumer **executes the provider's script components**, file writes included. The provider was saved unsolved; only the consumer was reopened and solved | LIVE | ledger C22a; `probes\out\run-20261122T125629Z-pid212804\P11c_dependency_runs_provider_script.json` | One test, one build. Chains of files, third-party components, a failing provider. Whether the whole provider solves or only what the `Shout` needs |
| E3 | The link is written in the consuming file: a `.ghz` is a zip (`version`, `Document.root`, `Requirements.root`), and inside the `Listen` object `Document.root` holds an item `Dependency` with the provider's absolute path as text segments, the file name again, an item `DependencyIndex`, and the published name | STATIC, bytes scanned for text | ledger C22b; `artifacts\rhino9-gh2\research\archive-dependency-peek\` | The binary format was **not parsed**. `DependencyB`, non-ASCII paths, `.ghdata` sources, cluster-embedded documents, files saved by the editor |
| E4 | GH2 has its own dependency API: `DocumentDependencies.CreateGraph` (documented as loading but not solving the files), `DependencyGraph` with `AllSources` / `AllTargets`, `ResolveDependency` (documented as loading, solving and caching the file), cycle and not-found exceptions, a graph viewer | STATIC, documentation text in the API graph | graph revision 2; types under `Grasshopper2.Doc` | Never called live in this campaign. It works per loaded document; no project or workspace type was found (a search result, not proof of absence) |
| E5 | GH2 clusters are embedded documents whose inputs and outputs are `Listen` / `Shout` objects; the "Reference Cluster" command has an empty handler in this build; 13 of 231 shipped examples contain a `Listen`, none across files | STATIC | ledger C23; `research\05-collections-dependencies-diff-migration.md` (sub-agent report, not fully re-checked) | Later builds |
| E6 | GH2's archive library `GrasshopperIO.dll` (110 KB, net8.0 and net48 builds) references only standard .NET libraries — no Rhino, no Grasshopper. It has a public `Archive.Read(path)` | STATIC | `research\archive-dependency-peek\grasshopperio-refs.out.txt` | **Never loaded outside Rhino.** Whether reading needs types from `Grasshopper2.dll` to make sense of a document |

### 3.2 GraphRoots

| # | Fact | Class | Evidence |
|---|---|---|---|
| G1 | An open standard plus a .NET 10 reference implementation: a graph store (Neo4j), a GraphQL API, a Grasshopper 1 importer, an import tool. Apache 2.0 | STATIC | checkout `README.md`, `GRAPHROOTS.md` |
| G2 | Model (schema version 2): libraries and their versions define component types; documents contain nodes with ports; ports are joined by edges; documents nest (clusters); documents have version parents; nodes belong to groups. Tool-specific data sits in namespaced keys (`gh.*`). A document version is identified by a hash of the file's contents | STATIC | `docs\graph-model.md`, `docs\graphql\schema.graphql` |
| G3 | Missing for this work at that checkout: no GH2 or `.ghz` support; no relation between separate files (only nesting and version parents); no values (the importer drops slider state and internalised data); no place for learned knowledge beyond flat keys | STATIC | same, plus `docs\importer-ignored-gh-data.md` |
| G4 | The GH1 importer uses McNeel's `GH_IO.dll`, copied from the user's own Rhino install and never committed | STATIC | `lib\README.md` |
| G5 | An open pull request (13 Nov) separates the store contract from Neo4j so backends can be swapped, with shared tests every backend must pass. Stated aim: scale to very many Grasshopper models | PUBLIC | `graphroots/GraphRootsApi` pull request 6, issue 5 |
| G6 | An open pull request adds a comparison of two document versions and a per-component state hash | PUBLIC | pull request 4 |
| G7 | An open issue proposes two new core relationships for cluster instances — a written proposal with a schema version bump. This is the pattern a new relationship follows | PUBLIC | issue 1 |
| G8 | No GH2 work is visible in any public branch, issue or pull request | PUBLIC | branch, issue and pull-request lists |
| G9 | Contributions to the specification need a signed contributor agreement; normative changes start as an issue; the group meets every two weeks | PUBLIC | `graphroots/GraphRootsSpec` |

The October research (a proposal, nothing implemented or sent) recommended adopting GraphRoots' graph and
version model, not reinterpreting its labels privately, keeping Neo4j and .NET 10 out of Rook's plug-ins, and
keeping Rook's extra facts as its own records that reference GraphRoots identities until an extension is agreed.

## 4. Proposal: the framing (Claude's wording; D4 confirms the modular-codebase reading, not F1–F3)

GH2 moves Grasshopper from a document you open to a codebase you build: files publish and read named values,
files declare the plug-ins they need, the runtime is headless and cancellable, and diagnostics and pass/fail
checks are structured. Claude's reading of what this means for Rook, which the owner has not confirmed point by point:

- **F1.** The unit of work is a project of definitions, not one canvas.
- **F2.** Execution across files (E2) is at the centre of the design, not a hazard at its edge. Trust in a file
  has to cover every file it reads from; a trusted folder plays the part of a project root.
- **F3.** Revision 3 of the campaign proposal puts the collection index late (slice S7) and lists "who depends
  on this file" and restructuring as opportunities. Claude thinks that order no longer fits D4. It has **not
  been revised**, and the owner has not asked for it to be.

## 5. Proposal: the project graph (Claude; not decided)

- **P1. One model of a project, built by reading files.** No Rhino, nothing runs. For each file: the names it
  publishes, the names it reads and from which file, and the links in both directions — including "who reads
  from this file", which GH2's own API gives only for loaded documents.
- **P2. Every tool addresses a file through that model** ("this file in this project").
- **P3. The agent's working loop** becomes: find the module, read its interface, open one file, edit, solve,
  check the files that read from it, compare, save.
- **P4. The order flips:** reader and index first; the bridge (D2) is project-aware from its first tool.

Three sources in one graph, kept marked (Claude's answer to S2; the owner has not responded to it):

- **K1. Given by GH2** — component catalogue, ports, help. Derived per build.
- **K2. Derived from a project** — files, interfaces, links. Exact, rebuildable, private to the user.
- **K3. Learned** — corrections, gotchas, what a module is for. The only part that cannot be rebuilt; attached
  to real nodes of K1 and K2.

Today's GH1 knowledge store links notes by overlap of tags, components and keywords
(`mcp_server\src\rook\learning\knowledge_evolution.py`); K2's links are declared in files and can be checked.
The GH1 store stays for GH1; its notes are not ported.

What tempers this: nothing McNeel ships uses cross-file links yet; McNeel is mid-build (E5); existing GH1
collections are single files with no links; the archive has been scanned, not parsed (E3).

## 6. Proposal: how to build it (Claude; **awaiting the owner's choice**)

| | O1. Shared reader, Rook index | O2. Python reader in Rook | O3. GraphRoots as Rook's store |
|---|---|---|---|
| Reads files with | McNeel's `GrasshopperIO.dll`, from the user's Rhino 9 | Rook's own parser of the binary format | As O1 |
| Rook stores the graph in | A local index Rook owns | A local index Rook owns | GraphRoots' service, run locally |
| Goes upstream | The same reader Rook runs | A second reader later, or a format description | The reader and a non-Neo4j storage backend |
| Main cost | Rook ships a small .NET tool | Reverse-engineering a format still in development | Depends on their service and an unmerged pull request |

Claude recommends **O1**: the contribution is the code Rook uses; Rook's index, cross-file links and learned
knowledge move at Rook's pace; and O1's output is what GraphRoots imports, so O3 stays possible later.

Dropped: asking GH2 inside Rhino for its dependency graph (loads every file, needs Rhino, gives GraphRoots nothing).

Under O1, Claude also proposes: write the reader once in .NET, shaped to be contributed; keep the cross-file
link in Rook's own records until GraphRoots agrees a relation; do not wait on upstream.

A design problem to bring to GraphRoots when there is working code: GH2 links files by path, resolved when the
file solves, while GraphRoots identifies a document by its contents. A stored version therefore does not say
which version of the provider it read. Something like a project revision — a set of paths bound to versions —
is missing from their model.

## 7. Open

- **Q1. Which approach (O1, O2, O3).** With the owner.
- **Q2. A throwaway check before designing O1:** load `GrasshopperIO.dll` in a plain .NET process and read one
  saved file. Not run. If it fails, O1 needs O2's parser.
- **Q3. What .NET runtime a tool outside Rhino can rely on** on a user's machine. Not checked.
- **Q4. How strict the open-time trust rule is** (proposal B1): trusted folders only (Claude's recommendation),
  or report without refusing. Put to the owner, not answered.
- **Q5. The licence position** on reading McNeel's assemblies and keeping text derived from their files
  (proposal B3). G4 is a precedent for using McNeel's own library from the user's install.
  Added after a second agent's review (2026-11-22): the agreement at `https://www.rhino3d.com/eula/` (page
  dated 6 March 2026, read that day) forbids reverse engineering, decompiling or disassembling the software and
  attempting to derive its structure, except where the law specifically requires that to be permitted, and
  forbids distributing any part of it. The page says nothing about plug-ins, the SDK or file formats. This
  bears on any reader of the `.ghz` format that Rook writes itself: what is known of the binary layout so far
  was taken from the code of `GrasshopperIO.dll` (the scratch parser `research\scratch\docmodel\tools\ghzparse.py`
  says so in its header, and so does the second agent's path layout), so nothing that exists is a clean-room
  reader. Separately, and not a licence matter: `GrasshopperIO.dll` reads with no size, count or depth limit
  visible in its read methods (STATIC, `research\archive-dependency-peek\grasshopperio-read-bounds.out.txt`),
  which is the technical reason a reader of Rook's own was suggested. Not legal advice; nobody qualified has
  looked at this.
- **Q6. What body of definitions the owner has in mind** — whose, GH1 today or new in GH2, how the files relate.
  Asked, not answered.
- **Q7. Not established:** chains and cycles of files; third-party providers; a failing provider; how
  `DependencyB` and `.ghdata` sources are written; whether GH2's own dependency API behaves as documented.
- **Q8. Review:** none of sections 4–6 and ledger row C22b has been reviewed by Astra or anyone else.

## 8. Where a second agent would help most

- **R1.** Challenge the framing in section 4 against the GH2 API graph: is "modular codebase" what the API
  shows, or is it read into a few types?
- **R2.** Check E3 and E6 independently, and say what a real parse of `Document.root` would need.
- **R3.** Test section 6 for a fourth approach, and for costs of O1 not listed.
- **R4.** Read GraphRoots' model and open issues and say how a cross-file relation and a project revision
  could fit it, or why they could not.
