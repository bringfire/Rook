# Rhino 9 and Grasshopper 2 — reference for Rook

Revised 2026-11-22 after two reviews. Built against **Rhino 9.1.26315.13001** (Grasshopper2 9.1.26315.13001,
MVID `be56e289-d5a6-4f83-a4e5-ea985d0cca6f`, .NET 10.0.15). The GH2 API is still changing.

**How to read this.** Every statement carries its evidence class from `claims-ledger.md`:
**[LIVE]** observed in a running Rhino 9 with the probe and its output saved · **[DOC]** stated by McNeel's
documentation · **[STATIC]** inferred from metadata and IL — what the code can do, not what it did ·
**[SOURCE]** read in McNeel's own source · **[?]** not established. Ledger ids (C8, A7, …) point to the row
with the evidence file and the limits of the claim.

## What is in this folder

| Path | What |
|---|---|
| `claims-ledger.md` | Every claim the proposal rests on, its evidence, and what the evidence does not cover |
| `probes\gh2_probes.py`, `probes\out\` | 16 live probes, each a named function that can be replayed, and their saved results. One folder per Rhino process run (`run-<process start>-pid<pid>\`); every result records the Rhino build, GH2 MVID, process id, run id and the SHA-256 of the probe script as it ran, and is never overwritten. The ledger cites `run-20261122T123519Z-pid135968\`; `run1-historical-pid189808\` is the first run, kept with a note on its limits |
| `api-graph\` | API graph + call graph (revision 2), self-test, rebuild script, query tool. Finds candidates; does not prove behaviour — see its README |
| `research\01…06-*.md` | Six research reports written by sub-agents. Each opens with a review-status banner; their own evidence tags are kept; corrections found on review are listed at the end of this file. Where a report and the ledger disagree, the ledger holds |
| `research\gh2-component-catalogue-live.tsv` | The 1,561 GH2 object types from a running Rhino 9, with the providing plug-in (written by probe P03) |
| `research\gh2-component-catalogue-static.tsv` | The same derived from the assemblies (1,456 component types) |
| `research\rook-gh1-surface.tsv` | Grasshopper 1 type and member names found in Rook's companion source by pattern matching. A rough inventory, **not** a measure of porting effort: it includes unrelated matches and misses names held in variables |
| `deploy\` | Rook 1.8.0 on Rhino 9: what is and is not established, evidence, journaled script, its tests and the check that those tests can fail |
| `review\` | The reviewer's findings, both rounds |

## The map

### 1. Hosting

- Rhino 9 ships Grasshopper 1 and Grasshopper 2 as separate plug-ins (GH2 id
  `8307876d-a461-4daa-bb77-eb3715925513`). In one start the GH1 assemblies were already loaded before
  anything asked for Grasshopper [LIVE C29].
- GH2 and its 15 component libraries load with no editor window: `PlugIn.LoadPlugIn(<GH2 id>)`, then
  `PluginServer.LoadAllScopedPlugins()`; 1,561 object types, `Editor.Instance` null [LIVE C1].
- Visible GH2 commands: `GH2`, `GH2ExamineFile`, `GH2FileDifference`, `GH2Plugins`, `GH2Log`, `SelBaked`,
  `GH2ShowBakeData`, `GH2WipeBakeData` and documentation/icon tools [LIVE]. `GH2` has options `Editor`,
  `Solver`, `Banner`, `Layout`, `Load`, `Open` [STATIC]; scripted syntax [?].
- Rhino 9 starts on .NET 8, 9 or 10, or .NET Framework [STATIC]. Here both Rhino 9 and Rhino 8 ran on
  .NET 10.0.15 and loaded Rook's `net8.0` companion [LIVE A1, A3].

### 2. Documents

| Concept | GH2 | Evidence |
|---|---|---|
| Active document | `Grasshopper2.UI.Editor.Instance.Canvas.Document` — may be a cluster's inner document | SOURCE, STATIC |
| Open documents | `Editor.Instance.Documents` (`DocumentBag` of `DocumentStack`s: root + nested cluster documents) | STATIC |
| Document | `Grasshopper2.Doc.Document`: `Objects`, `Solution`, `Undo`, `Methods`, `Dependencies`, `Globals`, `Display`, `CustomValues`, `File` | DOC |
| Identity | Nothing is saved in the file. `Identity` is a run-time Guid; `File.Path` is the association; `Hash` is a content hash. Path + hash cannot tell apart two open copies, unnamed documents or a nested cluster — use `Identity` plus the Rhino process and document | DOC; reviewer D2 |
| `Hash` | Equal for two loads of one file. Cached: after a raw edit it is **stale** until `Document.Modify()` is called | LIVE C11 |
| State | A document loaded by `DocumentIO` is `Inert`, unmodified, and solves | LIVE C5 |
| Open / save | `new DocumentIO(doc, trackFiles, reportErrors, retainRoot, resolvePlugins)`; `Open(path, blockingList, callback)`; `SaveCopy(path, contents, backup, stamp)`. Worked with no editor; the reopened file had the same ids, wires and hash | LIVE C5, C17 |
| Modal dialogs | Opening through the editor can raise a missing-plug-in dialog; `.gh`/`.ghx` raise a migration dialog | STATIC C24 |
| Edits | `Document.Methods` (undo-aware, each takes an `ActionList`) and `Document.Objects` (raw) | DOC, LIVE C11–C14 |

### 3. Files

- `.ghz` is a ZIP: `version`, `Document.root`, `Requirements.root` (binary node trees), optionally `Notes.txt`,
  thumbnails, snippet entries. 231 example files ship with Rhino 9.1; all were parsed [report 01]. Two of
  them (`Group.ghz`, `ThicknessDisplay.ghz`) carry an older `Plugins.txt` in place of `Requirements.root`
  [LIVE C30].
- `GrasshopperIO.dll` references only the base class library and read a `.ghz` in a plain .NET process
  [C18; reproduced by the reviewer].
- An object's blob carries its type id, .NET type name, plug-in, instance id, user name, layout, wires (on
  both ends), persistent data and created/modified user and time [report 01, observed in files].
- **Solving a file runs code — its own and that of the files it reads from** [LIVE C20, C22a]. A definition
  can contain scripts, load third-party components, read other files and write files on solve. Observed: one
  solve of a consumer file ran a script inside its provider file, and that script wrote a file to disk.
  Reading the archive does none of that —
  but an archive is still outside input, and the research reader in `research\scratch\docmodel\tools\`
  expands entries whole and recurses without a limit. A reader Rook ships needs byte, entry, depth and work
  limits.

### 4. Objects, naming, discovery

| Concept | GH2 | GH1 counterpart |
|---|---|---|
| Any canvas object | `IDocumentObject` (`DocumentObject` → `ActiveObject` → `Component` / `AbstractParameter`) | `IGH_DocumentObject` |
| Instance id | `InstanceId` (parameters have their own) | `InstanceGuid` |
| Type id | `[IoId("…")]` on the class = `ObjectProxy.Id` | `ComponentGuid` |
| Type description | `Nomen`: `Name`, `Info`, `Chapter`, `Section`, `Slot`, `Rank` | Name / Description / Category / SubCategory / Exposure |
| Instance label | `UserName` | `NickName` |
| Enabled / preview | `Activity`, `Display` | `Locked`, `Hidden` |
| Catalogue | `ObjectProxies.Proxies`, `FindById`, `Chapters`, ranked `Search`; `proxy.Emit()` | `ComponentServer.ObjectProxies` |
| Per-object metadata | `CustomValues`, saved in the file | none |

- Catalogue: 1,561 types from 15 plug-ins; 47 obsolete, 154 hidden; one visible name repeats [LIVE C2].
- 1,454 of 1,455 `[IoId]` literals in the assemblies equal a live proxy id [C3]. That shows the id is fixed
  for a given binary. It says nothing about future builds or third-party plug-ins. GH1 type ids are also
  meant to be fixed [DOC C4]; the earlier claim that GH2 differs from GH1 here is withdrawn.
- A proxy carries no port list; ports are known only from an emitted instance [STATIC, report 02]. Emitting
  an instance runs that plug-in's constructor — for a third-party type that is running third-party code.

### 5. Components, parameters, wires, values

- `Component.Parameters.Inputs` / `Outputs`; authoring is `AddInputs` / `AddOutputs` / `Process(IDataAccess)`.
- Wires are ids. Only the static `Connections` methods change them. `Connect` validates and throws named
  errors — observed: "Source and target must be different parameters." [LIVE C14].
- A slider's value is set with `slider.InternalSlider.Values.Assign(decimal)`; it persists through save and
  reopen, starts a solution by itself, and leaves `Modified` false [LIVE C8, C12]. `InternalNumber` has no
  setter. Other setters (toggle, text, colour, value list, generic persistent data) are [STATIC, report 02].
- Parameter modifiers: one immutable `Modifiers` value with 13 switches (Flatten, Graft, Simplify, Reverse,
  Trim, Sort, Randomise, Renumber, Increment, RemoveNullItems, RemoveInvalidItems, RemoveEmptyTwigs,
  RemoveMetaData), plus an expression and hard/soft meta data per parameter [DOC + STATIC, reports 02, 03].
- The GH1 panel became three objects (`DataPanelObject` display-only, `TextInputObject`, `ValueObject`);
  value-list items have no public setter [STATIC, report 02].

### 6. Data

- A parameter's data is an immutable tree of twigs (GH1 "branches"). Items are plain values: probes read
  `str`, `float` and `int` items directly [LIVE]. A pear is item + meta data + exact type [DOC].
- `param.State.Data.Tree()` gives `PathCount`, `LeafCount` (items including nulls), `ItemCount` (non-null),
  `NullCount`, `MetaCount`, `NonNullItems` [LIVE P04].
- After a script error the output held one `Grasshopper2.Types.MissingData` item, and that value was passed
  to the next component [LIVE C20]. A reader must treat `MissingData` as "no result", not as a value.
- Meta data, mixing recipes, type assistants and the 422 graded conversions are [DOC + STATIC, report 03].

### 7. Solver

- `Document.Solution.Start()` returns an unfinished task; `SolutionStarted`, `Completed` and `Stopped` were
  raised on a thread-pool thread while `SolutionAboutToStart` was raised on the calling thread [LIVE C6].
  Those are the solver's lifecycle callbacks; the thread a component's own code runs on was not observed.
- A `Start` with nothing to compute returns a completed task and raises `SolutionAboutToStart` only [LIVE C7].
  So counting `SolutionStarted` alone cannot tell "no start" from "a start with no work"; the table below
  counts both events.
- **What follows an action, within two seconds** [LIVE C8]:

  | No start event (neither of the two) | "About to start" only: nothing to compute | A solution ran |
  |---|---|---|
  | `obj.Expire()` | `Undo()` of an object nothing was connected to | `Solution.DelayedExpire(obj)` |
  | raw `Objects.Add` | | `slider.InternalSlider.Values.Assign(...)` |
  | `Methods.DropObject` + `Undo.Do(record)` | | `Undo()` / `Redo()` of a wired edit |
  | a whole wired edit: `DropObject` + `Connect` + `Undo.Do(record)` | | |

  "No start event" is not "no request": GH2 has a separate request gate, and a request queued or turned
  away without an event would look the same. After the wired edit the component was `Expired` and its
  output still read the old data until a solve was asked for [LIVE C8a]. So a tool cannot assume it controls when solves happen, cannot assume one follows an
  edit, and must not read outputs after an edit without solving and checking the phase.
- With the process-wide switch `SolutionServer.EnableSolutions` off, `Start` returns a cancelled task
  [LIVE C9].
- Blocking the UI thread on a solve can deadlock [DOC + STATIC C10; not reproduced]. McNeel's shipped tools
  await `Start` with a timeout; their older source blocked [SOURCE].
- A compile error and a run-time exception in a script both leave the component `Completed` with an `Error`
  message [LIVE C20]. A **faulted** object is documented to keep its previous data [DOC + SOURCE C21]; no
  fault was produced in any probe.

### 8. Undo

- `Document.Undo` is a tree of records [DOC]. A raw `Objects.Add` recorded nothing [LIVE C11]; other raw
  edits were not measured.
- One `ActionList` passed through `Methods.DropObject` and `Connections.Connect`, submitted once, gave one
  record named "Rook Edit" with 2 actions; undo and redo restored the same object ids and wires [LIVE C13].
- Limits that matter [LIVE C14]: an empty list gives no record; two consecutive renames of one object left
  **one** undo node (merged or the second dropped — not determined); a batch that threw half-way left its
  first change in the document with no record.

### 9. Many files that work together

| Mechanism | What it is | Evidence | Open |
|---|---|---|---|
| Shout → Listen across files | A `Listen`'s value comes from its provider file and is not stored in the consumer: the provider was saved unsolved, rewritten from 5 to 9 while nothing was open, and the consumer reopened alone held nothing until solved, then `9.0` | LIVE C22 | whether the file is read at open or at solve; one Rhino process; relative paths after a move, re-solve when the provider changes under an open consumer, cycles, missing provider, `.3dm`/text providers |
| …and that runs the provider's code | With a C# script between the provider's slider and its `Shout`, saved unsolved: one solve of the reopened consumer executed the script (marker file written) and the consumer read its result, `14.0` | LIVE C22a | third-party components in a provider; chains of providers; a failing provider |
| Names a file publishes | `DocumentDependencies.DataFileSources(file)` returned `["Offset"]` | LIVE C22 | — |
| Dependency graph | `Dependencies.CreateGraph(token)` returned a `DependencyGraph` holding one file pair for that consumer; documented to load upstream files without solving | LIVE C22 + DOC | upstream only; "who depends on this" does not exist in GH2 |
| Cluster | Embedded document; identical clusters share storage by content hash | STATIC, report 05 | linked clusters: the command's handler is empty in this build [C23] |
| Snippets | `.ghz` files in a watched folder; inserting copies | STATIC | none ship |
| Plug-in manifest | `Requirements.root`: plug-in id, version, object type ids used (229 of 231 examples; the other two have `Plugins.txt`) | observed in files; read outside Rhino; C30 | files from other GH2 builds |
| Placeholders, package restore | Objects of a missing plug-in survive open + save; missing plug-ins can be fetched | DOC + STATIC | not run |
| Structural diff | `new Differences(a, b)`: 0 for equal files, 1 `Object` for an added object, **0 for a value-only change** | LIVE C15 | wire, layout, modifier differences |
| Value diff of two saved files | `GrasshopperIO` `Node.FindDifferences(…, ItemData)` reported `4.00 → 7.00` | LIVE C16 | compares stored data, not computed results; child matching is positional |
| GH1 migration | Through GH1 and a dialog; ~510 rule sites in 38 tables | STATIC C24, C25 | not run; coverage is an estimate |
| Bake identity | Baked objects carry a key; `Update` replaces matches | DOC C26 | whether Rhino object ids survive |

No project or workspace type was found in GH2's API [STATIC, report 05 — an absence in the graph is a lead,
not a finding].

### 10. Scripts, plug-ins, and McNeel's own AI features

- `CSharpComponent.Create(title, source)` works. Its pins did not follow the `RunScript` signature in the
  two cases tried: with a different signature they stayed `X`, `Y` in and `out` (the console) and `A` out, and the script failed to
  compile because its variables did not exist. Pins have to be set explicitly. `Threading` is
  `SingleThreaded`; source is replaced through `IScriptComponent.Text` followed by `Expire()` and a solve
  [LIVE C19, C20].
- A GH2 plug-in is an `.rhp` with a `Grasshopper2.Framework.Plugin` subclass; GH2 does not load `.gha`
  [STATIC, report 06].
- **GH2 ships its own LLM component** — "AI Component" (`Components.Descriptive.AiComponent`, hidden rank):
  the user types a prompt and an Anthropic, Gemini or OpenAI-compatible backend returns C# that becomes the
  component's logic [catalogue row LIVE; behaviour STATIC C27]. This is McNeel's counterpart to Chirp.
- McNeel's `RhinoAI` plug-in: 42 MCP tools (12 `g2_*`), an HTTP listener per document from port 10500, a
  stdio router, an agent panel hosting Claude, Codex or Gemini. Its GH2 tools place, wire, add sliders,
  delete, solve and read; the call graph shows no GH2 undo record being built [STATIC C28].

## Corrections to earlier statements

| Earlier statement | Correction |
|---|---|
| "Nothing solves by itself" (first concept map; report 04 summary F2) | Wrong as written. See section 7 table [C8] |
| "GH2 type ids are stable, unlike GH1" | GH1 ids are also meant to be fixed [C4]. GH2 ids are fixed per binary; future builds unverified |
| "One action list gives one undo record that undoes exactly" | True for the case tested; records can merge, be empty, or be missing after a failure [C14] |
| "Raw edits leave the hash stale" | True until `Document.Modify()` is called [C11] |
| "GH2's diff does not report value changes (the archive diff does)" | First check of this was void (a probe bug, ledger section D); re-tested properly and confirmed [C15, C16] |
| "Script iterations run multi-threaded by default" (report 06) | A new C# script component reports `SingleThreaded` [C19] |
| "A `Start` with nothing to compute raises no events" (report 04) | It raises `SolutionAboutToStart` [C7] |
| "204 example files" | 231 in Rhino 9.1 (204 was the 9.0 build) |
| "Rhino 9 does not pick plug-ins up from `9.0\Plug-ins`; it falls back to Rhino 8's record" | Two observations, not a rule; other explanations are not ruled out [A7–A10] |
| "65 of ~120 GH1 member names also exist in GH2" | A pattern count, not a measure of anything; withdrawn |
| Graph revision 1 | Mis-attributed 24 overload groups; replaced by revision 2 [B1–B4] |
| "`Undo()` of an unconnected object starts no solution" (first solver table) | It requests a start that finds nothing to compute; the first table counted only `SolutionStarted` and could not see that [C8, ledger D2] |
| "The `callers` query lists who calls a method" (graph README) | It listed none for generic methods until fixed [B6] |
| "Archive reads are safe on any input" (proposal revision 2) | They run no definition code, but must be bounded; the research reader is not [proposal B1] |
| "The manifest is in each file" | In 229 of 231 examples as `Requirements.root`; in two as `Plugins.txt` [C30] |
